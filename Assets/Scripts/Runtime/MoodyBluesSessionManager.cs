using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Jobs;
using UnityEngine.SceneManagement;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MoodyBlues.Tests.EditMode")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MoodyBlues.Tests.PlayMode")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MoodyBlues.EditorTools")]

namespace MoodyBlues
{
    /// <summary>
    /// Walks the scene once at startup to assign every relevant Transform a permanent, never-reused
    /// ObjectID, then samples each tracked Transform at a fixed capture rate, diffs it against the
    /// last state sent, and streams the changes via MoodyBluesStreamer. Also the registry
    /// ObjectEvents uses to register/unregister runtime-spawned objects into the same ID space.
    /// See Spec.md Sections 4-5.
    ///
    /// Governing model (Spec.md Section 1): transform state is *polled* once per capture tick;
    /// every other event is *injected* the instant it happens, carrying its own TimeStamp. That is
    /// why there is no runtime watching for spawns, deletes, or reparents -- ObjectEvents, called
    /// around the real Unity call, emits those directly.
    /// </summary>
    /// <remarks>
    /// Execution order -32000 (the earliest Unity allows) makes Awake the first thing that runs
    /// in the scene, before any game script. That is the moment the scene is walked, its
    /// load-time state captured and its structural hash taken: all three see the scene exactly as
    /// saved, which is what the editor export describes. A script that randomises a position,
    /// spawns or destroys in Awake or Start therefore does not change the hash or the IDs; those
    /// changes reach the receiver as ordinary events in the start-of-recording snapshot.
    ///
    /// Unity applies an execution order to every callback of a component, so the work that has
    /// to run AFTER the game's scripts (the capture tick in LateUpdate, the auto start and the
    /// deferred StartRecording calls in Start) lives in a small separate component,
    /// <see cref="MoodyBluesTickDriver"/>, ordered at 1000 and added by Awake.
    ///
    /// MoodyBluesRuntimeManager's prefab library is walked virtually from the prefab assets in
    /// that same Awake; nothing is instantiated.
    /// </remarks>
    [DefaultExecutionOrder(-32000)]
    public partial class MoodyBluesSessionManager : MonoBehaviour
    {
        /// <summary>
        /// Capture rate in Hz, deliberately decoupled from the physics timestep. Sampling used to
        /// run in FixedUpdate, which tied data volume to a host-game setting that has nothing to
        /// do with replay fidelity -- a project on a 100Hz fixed timestep paid double for no
        /// visible gain.
        /// </summary>
        public const float DefaultCaptureHz = 40f;

        /// <summary>Transforms handed to one worker per batch by ScheduleReadOnly.</summary>
        private const int DiffJobBatchSize = 32;

        private const int InitialCapacity = 256;

        [Header("Config")]
        [SerializeField]
        [Tooltip("Optional per-scene settings (Assets > Create > MoodyBlues > Scene Config): recording mode, " +
                 "scene export and quantization ranges. Without one, the defaults are used. The record " +
                 "key is set once for the project in MoodyBlues > Settings.")]
        private MoodyBluesClientConfig config;

        // Created in Awake when no config is assigned; destroyed with this component.
        private MoodyBluesClientConfig _defaultConfig;

        // The project's backend connection, from MoodyBluesProjectSettings, resolved in Awake.
        private MoodyBluesConnection _connection;

        [Header("Capture")]
        [SerializeField]
        [Tooltip("Transform sampling rate in Hz. Independent of the physics timestep. Sampling " +
                 "happens at most once per frame, so below this rate the effective capture rate " +
                 "degrades to the frame rate.")]
        [Range(1f, 120f)]
        private float captureHz = DefaultCaptureHz;

        public static MoodyBluesSessionManager Instance { get; private set; }

        // ---- Identity -------------------------------------------------------------------------
        // Maintained synchronously, so every lookup works the instant RegisterTransform returns --
        // before the next capture tick drains the pending queue below. The load-state capture
        // depends on this during the Awake walk, which happens before any tick has run.
        private readonly Dictionary<Transform, ushort> _idByTransform = new();
        private readonly Dictionary<ushort, Transform> _transformById = new();

        // int rather than ushort so RegisterTransform can detect running past ushort.MaxValue
        // instead of wrapping to 0, which is the reserved skip marker. Starts at 1.
        private int _nextObjectId = 1;
        private bool _warnedIdExhaustion;

        // ---- Capture set (structure of arrays, all index-aligned) -----------------------------
        private TransformAccessArray _transforms;
        private NativeList<TrackedState> _states;
        private NativeList<ushort> _objectIds;
        private NativeList<SampledTransform> _sampled;

        // Single flag the diff job raises when it meets a destroyed transform (see TransformDiffJob).
        private NativeArray<int> _anyInvalid;
        private readonly Dictionary<ushort, int> _indexById = new();

        // ---- Deferred mutation ----------------------------------------------------------------
        // The capture arrays only change at tick start. That keeps the set stable for the whole
        // tick, and batches TransformAccessArray.Add/RemoveAtSwapBack (which touch Unity's
        // transform hierarchy bookkeeping) instead of paying for them one spawn at a time.
        private readonly List<PendingRegistration> _pendingRegistrations = new();
        private readonly List<ushort> _pendingUnregistrations = new();

        // IDs in the order they were assigned, the initial walk first. Includes the virtual
        // template IDs, which have no Transform.
        private readonly List<ushort> _registrationOrder = new();
        private readonly HashSet<ushort> _virtualIds = new();

        private MoodyBluesStreamer DataStreamer;
        public MoodyBluesStreamer Streamer => DataStreamer;

        private MoodyBluesMaintenanceSystem _maintenance;

        /// <summary>Set for one tick after dropped events broke the delta chain (see ConsumeResyncRequest).</summary>
        private bool _forceAbsoluteThisTick;

        private double _captureAccumulator;

        // Set when recording is switched off, the project has no connection, or an unrecoverable
        // error happened. Nothing records and nothing contacts the backend for the rest of this run.
        private bool _inert;

        // ---- Encode diagnostics ---------------------------------------------------------------
        // Reported in EndSession so a too-tight quantization range surfaces as a number instead
        // of as motion that silently tops out. The _warned* flags keep the console usable: these
        // conditions repeat every tick once they start.
        private long _deltaPromotionCount;
        private long _rotationWidenCount;
        private long _hardClampCount;
        private bool _warnedPromotion;
        private bool _warnedHardClamp;

        /// <summary>Per-session encode diagnostics. Surfaced in EndSession.</summary>
        public (long DeltaPromotions, long RotationWidenings, long HardClamps) EncodeDiagnostics =>
            (_deltaPromotionCount, _rotationWidenCount, _hardClampCount);

        // Hash of the scene's structure as taken in Awake; see TryInitializeScene.
        private string _structuralHash;

        /// <summary>The structural half of the scene hash, as walked in Awake.</summary>
        internal string StructuralHash => _structuralHash;

        /// <summary>The full scene hash the handshake sends.</summary>
        internal string SceneHash => _sceneHash;

        private double CaptureInterval => 1.0 / Mathf.Max(1f, captureHz);

        private readonly struct PendingRegistration
        {
            public readonly ushort ObjectId;
            public readonly Transform Target;
            public readonly TrackedState Seed;

            public PendingRegistration(ushort objectId, Transform target, TrackedState seed)
            {
                ObjectId = objectId;
                Target = target;
                Seed = seed;
            }
        }

        private void Awake()
        {
            Instance = this;

            if (config == null)
            {
                // No scene config: record with the defaults. Each recorded scene used to need one;
                // now only scenes that change a setting do.
                _defaultConfig = ScriptableObject.CreateInstance<MoodyBluesClientConfig>();
                _defaultConfig.hideFlags = HideFlags.DontSave;
                config = _defaultConfig;
            }

            if (!config.RecordingEnabled)
            {
                // Recording switched off for this build: stay completely inert. No scene walk, no
                // native allocations, no backend calls. Teardown is still safe to reach
                // afterwards -- every step of it is guarded.
                _inert = true;
                enabled = false;
                return;
            }

            if (!MoodyBluesProjectSettings.TryGetRecordConnection(out _connection, out string connectionError))
            {
                Debug.LogWarning($"MoodyBluesSessionManager on '{name}': {connectionError} This scene is not recorded.");
                _inert = true;
                enabled = false;
                return;
            }

            // Ranges have to be in place before anything is encoded, and before the scene walk
            // below seeds the baselines the dispatcher will quantize against.
            config.ApplyQuantizationRanges();

            _transforms = new TransformAccessArray(InitialCapacity);
            _states = new NativeList<TrackedState>(InitialCapacity, Allocator.Persistent);
            _objectIds = new NativeList<ushort>(InitialCapacity, Allocator.Persistent);
            _sampled = new NativeList<SampledTransform>(InitialCapacity, Allocator.Persistent);
            _anyInvalid = new NativeArray<int>(1, Allocator.Persistent);

            if (!TryInitializeScene())
            {
                _inert = true;
                enabled = false;
                return;
            }

#if UNITY_EDITOR
            MoodyBluesAudit.NotifySessionReady(this);
#endif

            // Separate component so the capture tick and the auto start still run after every
            // other script's LateUpdate/Start; see the class remarks.
            var driver = gameObject.AddComponent<MoodyBluesTickDriver>();
            driver.hideFlags |= HideFlags.HideInInspector;
            driver.Bind(this);
        }

        /// <summary>
        /// Walks the scene, assigns every ObjectID, and captures the load-time state and the scene
        /// hash, all in the same instant: the first Awake, so before any game script ran. False
        /// (after logging) if the scene cannot be recorded.
        /// </summary>
        private bool TryInitializeScene()
        {
            _sceneId = SceneIdentity.GetCurrentSceneId();
            if (string.IsNullOrEmpty(_sceneId))
            {
                // Already logged by SceneIdentity. Without a scene ID the backend cannot file
                // anything, so behave as if recording were switched off.
                return false;
            }

            Scene scene = SceneManager.GetActiveScene();

            // The prefab library is walked from the prefab assets, as if the templates sat under
            // RuntimeManager/PrefabInstanceLibrary (the editor export builds them for real).
            MoodyBluesRuntimeManager host = SceneWalk.FindLibraryHost(scene);
            var walk = new List<SceneWalk.Node>(InitialCapacity);
            SceneWalk.Collect(scene, walk, host != null ? host.transform : null, host != null ? host.Prefabs : null);

            if (walk.Count > ushort.MaxValue)
            {
                Debug.LogError(
                    $"MoodyBluesSessionManager: the scene has {walk.Count} objects, more than the {ushort.MaxValue} ObjectIDs " +
                    "a recording can address. This scene is not recorded.");
                return false;
            }

            for (int i = 0; i < walk.Count; i++)
            {
                ushort id = walk[i].IsVirtual ? ReserveVirtualId() : RegisterTransform(walk[i].Transform);
                if (id != i + 1)
                {
                    Debug.LogError($"MoodyBluesSessionManager: ObjectID {id} was assigned where the walk expects {i + 1}. This scene is not recorded.");
                    return false;
                }
            }

            BuildTemplates(walk, host != null ? host.Prefabs : null);
            CaptureLoadStates();

            _structuralHash = SceneHasher.ComputeStructuralHash(scene.name, walk);
            string contentHash = SceneContentHash.For(scene);
            _sceneHash = SceneHasher.Combine(contentHash, _structuralHash);
            return true;
        }

        /// <summary>
        /// Drives capture on an accumulator rather than a Unity timestep callback.
        ///
        /// LateUpdate specifically (driven by <see cref="MoodyBluesTickDriver"/>, ordered after every
        /// other script): it runs after animation and after every Update, so it observes
        /// the transform state the frame actually rendered -- including physics interpolation --
        /// which is what the player saw and therefore what a replay should reproduce.
        /// </summary>
        internal void Tick()
        {
            if (_inert || !isActiveAndEnabled) return;

            MoodyBluesLog.DrainOffThreadQueue(this);
            UpdateRecordingLifecycle();

            // Connection upkeep runs every frame on the real clock, independent of the capture
            // rate: a paused game must still hold its connection open.
            _maintenance?.Tick(Time.unscaledDeltaTime, Time.timeAsDouble);

            // Time.deltaTime (scaled), to match Time.timeAsDouble on the wire. At timeScale 0.5
            // this captures 40 samples per *game* second; at timeScale 0 it captures nothing and
            // the timestamp doesn't advance, so a pause shows up in the replay as a pause.
            _captureAccumulator += Time.deltaTime;

            double interval = CaptureInterval;
            if (_captureAccumulator < interval) return;

            // At most one sample per frame. Reading the same transforms twice within a frame
            // returns identical values, so a catch-up sample would cost a full pass and produce
            // nothing but zero-delta events. The leftover is clamped to a single interval so a
            // long hitch can't build a backlog it could never work off.
            _captureAccumulator -= interval;
            if (_captureAccumulator > interval) _captureAccumulator = interval;

            TimedCaptureTick();
        }

        private void TimedCaptureTick()
        {
#if UNITY_EDITOR
            CaptureTickCount++;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            CaptureTick();
            LastCaptureTickMs = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#else
            CaptureTick();
#endif
        }

        /// <summary>
        /// Test seam: builds the capture set over <paramref name="targets"/> and attaches
        /// <paramref name="streamer"/>, without Awake's project-settings, scene-walk and handshake
        /// requirements. Everything is dropped again by OnDestroy.
        /// </summary>
        internal void InitializeCaptureSetForTests(MoodyBluesStreamer streamer, IReadOnlyList<Transform> targets)
        {
            DisposeCaptureSet();
            _transforms = new TransformAccessArray(InitialCapacity);
            _states = new NativeList<TrackedState>(InitialCapacity, Allocator.Persistent);
            _objectIds = new NativeList<ushort>(InitialCapacity, Allocator.Persistent);
            _sampled = new NativeList<SampledTransform>(InitialCapacity, Allocator.Persistent);
            _anyInvalid = new NativeArray<int>(1, Allocator.Persistent);

            _inert = false;
            DataStreamer = streamer;
            foreach (Transform t in targets) RegisterTransform(t);
            DrainPendingMutations();
        }

        internal void CaptureTickForTests() => TimedCaptureTick();

        /// <summary>Test seam: makes events go to <paramref name="streamer"/> as if a recording were running, without any connection.</summary>
        internal void AttachStreamerForTests(MoodyBluesStreamer streamer) => DataStreamer = streamer;

        private void CaptureTick()
        {
            // Drains even when nothing is recording: otherwise the pending queue would grow until
            // the next StartRecording and then land in one spike.
            DrainPendingMutations();

            if (DataStreamer == null) return;
            if (_transforms.length == 0) return;

            // A dropped event breaks every affected object's delta chain and can lose lifecycle
            // events too (spawns, parents, deletes, visibility), and a completed send is not a
            // delivered one. So every resync re-sends the absolute transforms and the session's
            // state; the receiver treats all of it as idempotent. Connected first: the request is
            // consumed, and taking it while the socket is down would lose it.
            if (DataStreamer.IsConnected && DataStreamer.ConsumeResyncRequest())
            {
                _forceAbsoluteThisTick = true;
                ResendSessionState(DataStreamer);

                Debug.LogWarning(
                    $"MoodyBluesSessionManager: re-sending the session state and absolute transforms for " +
                    $"{_transforms.length} object(s) because events were dropped or the connection was re-established.");
                Audit(AuditCategory.Tracking, AuditSeverity.Warning, "tracking:resync",
                    $"Resync (events dropped or reconnected); re-sent session state and absolute transforms for {_transforms.length} object(s).");
            }

            if (RunDiffJob())
            {
                // The job met a destroyed transform. Sweep, then sample again: removal swap-backs
                // the capture arrays, so the indices the first pass wrote are stale. Rare enough
                // (an unhooked Destroy, or a delayed one) that the second pass is irrelevant.
                SweepDestroyedTransforms();
                if (_inert || _transforms.length == 0) return;
                RunDiffJob();
            }

#if UNITY_EDITOR
            LastSampledTick = CaptureTickCount;
#endif
            SerializeChangedTransforms();
            DataStreamer.FlushIfFull();

            _forceAbsoluteThisTick = false;
        }

        /// <summary>Returns true if the job found a destroyed transform in the capture set.</summary>
        private bool RunDiffJob()
        {
            _anyInvalid[0] = 0;

            var job = new TransformDiffJob
            {
                States = _states.AsArray(),
                Sampled = _sampled.AsArray(),
                Gate = Serializer.ChangeGate,
                AnyInvalid = _anyInvalid,
            };

            // Scheduled and completed within this tick: no user code can run in between, so the
            // capture arrays cannot be mutated underneath the job.
            job.ScheduleReadOnly(_transforms, DiffJobBatchSize).Complete();
            return _anyInvalid[0] != 0;
        }

        private void SerializeChangedTransforms()
        {
            // Set the first time this tick actually enqueues something, so exactly one TimeStamp
            // goes out per tick and only for ticks with something to report.
            bool timeStampSentThisTick = false;

            int count = _transforms.length;
            for (int i = 0; i < count; i++)
            {
                SampledTransform sample = _sampled[i];
                if (!_forceAbsoluteThisTick && !sample.AnythingChanged) continue;

                if (!timeStampSentThisTick)
                {
                    DataStreamer.EnqueueTimeStamp(Time.timeAsDouble);
                    timeStampSentThisTick = true;
                }

                TrackedState last = _states[i];

                var data = new TransformData
                {
                    ObjectId = _objectIds[i],

                    // Absolute when recovering from dropped events: the receiver's baseline for
                    // this object is unknown, so a delta against our own baseline would be wrong.
                    SendTrue = _forceAbsoluteThisTick,

                    PositionChanged = sample.PositionChanged,
                    RotationChanged = sample.RotationChanged,
                    ScaleChanged = sample.ScaleChanged,
                    currentPosition = sample.Position,
                    currentRotation = sample.Rotation,
                    currentScale = sample.Scale,
                    previousPosition = last.LastSentPosition,
                    previousRotation = last.LastSentRotation,
                    previousScale = last.LastSentScale,
                };

                TransformEncodeResult encoded = DataStreamer.EnqueueTransform(data);
                if (!encoded.Wrote) continue;

                AccumulateEncodeDiagnostics(encoded, _objectIds[i]);

                _states[i] = TrackedState.From(encoded);
            }
        }

        // ---- Capture set maintenance ----------------------------------------------------------

        private void DrainPendingMutations()
        {
            // Registrations before unregistrations: an object registered and then unregistered in
            // the same frame has to net to nothing, and processing removals first would leave the
            // later insertion standing.
            if (_pendingRegistrations.Count > 0)
            {
                for (int p = 0; p < _pendingRegistrations.Count; p++)
                {
                    PendingRegistration pending = _pendingRegistrations[p];

                    // An empty spawn that got a RectTransform before its first tick keeps its ID.
                    if (pending.Target == null && TryRebindEmpty(pending.ObjectId)) pending = _pendingRegistrations[p];

                    if (pending.Target == null)
                    {
                        // Spawned and then destroyed with a raw Destroy before the first tick: it
                        // never reached the capture set, so the sweep cannot see it. The receiver
                        // still got its InstantiateObject (or will, in the snapshot), so say it died.
                        // Skipped if the object was unregistered properly, which already told it.
                        if (_transformById.ContainsKey(pending.ObjectId))
                        {
                            AuditDestroyedWithoutHook(pending.ObjectId, null);
                            EmitDelete(pending.ObjectId);
                            ForgetObject(pending.ObjectId, pending.Target);
                        }
                        continue;
                    }

                    if (_indexById.ContainsKey(pending.ObjectId)) continue;

                    _indexById[pending.ObjectId] = _transforms.length;
                    _transforms.Add(pending.Target);
                    _states.Add(pending.Seed);
                    _objectIds.Add(pending.ObjectId);
                }

                _pendingRegistrations.Clear();
            }

            if (_pendingUnregistrations.Count > 0)
            {
                foreach (ushort id in _pendingUnregistrations)
                {
                    RemoveFromCaptureSet(id);
                }

                _pendingUnregistrations.Clear();
            }

            if (!CaptureArraysAligned()) return;

            ResizeSampledToCaptureSet();
        }

        private void ResizeSampledToCaptureSet()
        {
            if (_sampled.Length != _transforms.length)
            {
                _sampled.ResizeUninitialized(_transforms.length);
            }
        }

        /// <summary>
        /// TransformAccessArray is maintained by the engine, which receives native notifications
        /// when a contained transform is destroyed. If it ever evicts an entry on our behalf,
        /// _transforms would shrink while _states/_objectIds did not -- misaligning every index
        /// past that point and attributing the wrong ObjectID to the wrong transform, silently.
        /// Two integer compares per tick rules that out; on failure this stops the recording.
        /// </summary>
        private bool CaptureArraysAligned()
        {
            if (_transforms.length == _states.Length && _transforms.length == _objectIds.Length) return true;

            Debug.LogError(
                "MoodyBluesSessionManager: capture arrays are misaligned " +
                $"(transforms={_transforms.length}, states={_states.Length}, ids={_objectIds.Length}). " +
                "Something mutated the TransformAccessArray outside the drain step. Stopping the " +
                "recording rather than emitting events against the wrong ObjectIDs.");
            FailFatally(Serializer.SessionEndReason.ClientError);
            return false;
        }

        /// <summary>
        /// Catches transforms destroyed without telling the recorder (ObjectEvents.Destroying), for
        /// example a Destroy the hooks never saw, or a Destroy(go, delay) that has now run.
        ///
        /// This is deliberately NOT development-only: a dead entry left in the capture set would
        /// be sampled as garbage, and the receiver would never learn the object is gone. The per-tick detection lives in <see cref="TransformDiffJob"/>
        /// (<c>TransformAccess.isValid</c>), so this managed walk only runs on a tick where the job
        /// flagged one, or where the set is about to be read on the main thread (the start snapshot).
        /// </summary>
        private void SweepDestroyedTransforms()
        {
            int i = 0;
            while (i < _transforms.length)
            {
                Transform t = _transforms[i];
                if (t != null)
                {
                    i++;
                    continue;
                }

                ushort deadId = _objectIds[i];

                // Not dead: an empty spawn whose Transform was replaced (a RectTransform was added).
                if (TryRebindEmpty(deadId))
                {
                    i++;
                    continue;
                }

                AuditDestroyedWithoutHook(deadId, t);

                EmitDelete(deadId);

                // The wrapper the lookups were filed under. TransformAccessArray hands back a real
                // null for a destroyed transform, which would leave its _idByTransform entry behind.
                _transformById.TryGetValue(deadId, out Transform filed);
                ForgetObject(deadId, filed);
                RemoveFromCaptureSet(deadId);

                // Do NOT advance: RemoveAtSwapBack moved the last element into slot i.
            }

            ResizeSampledToCaptureSet();
        }

        private void RemoveFromCaptureSet(ushort id)
        {
            if (!_indexById.TryGetValue(id, out int index)) return;

            int last = _transforms.length - 1;
            ushort movedId = _objectIds[last];

            // Swap-back across all three arrays in lockstep. Intra-tick ordering between distinct
            // objects therefore isn't stable run to run, which carries no meaning: every event in
            // a tick shares that tick's single TimeStamp.
            _transforms.RemoveAtSwapBack(index);
            _states.RemoveAtSwapBack(index);
            _objectIds.RemoveAtSwapBack(index);

            _indexById.Remove(id);
            if (index != last)
            {
                _indexById[movedId] = index;
            }
        }

        // ---- Public registry API --------------------------------------------------------------

        private void WarnIdsExhausted()
        {
            if (_warnedIdExhaustion) return;
            _warnedIdExhaustion = true;
            Audit(AuditCategory.Tracking, AuditSeverity.Error, "tracking:ids",
                $"The {ushort.MaxValue}-ObjectID space is exhausted; further objects are not recorded.");
            Debug.LogError(
                $"MoodyBluesSessionManager: exhausted the {ushort.MaxValue}-ObjectID space for this " +
                "recording. Further objects will not be recorded. IDs are never reused, so a recording " +
                "that spawns and destroys continuously will eventually reach this -- pool and reuse " +
                "spawned objects instead of destroying them, or shorten the recording.");
        }

        /// <summary>
        /// Registers a whole spawned subtree as one block of consecutive ObjectIDs, in the order
        /// given (walk order, root first). A receiver maps the block onto the template's subtree by
        /// position, so the IDs must be consecutive: if the ID space cannot hold the whole block,
        /// nothing is registered and 0 is returned. Otherwise returns the root's ID.
        /// </summary>
        public ushort RegisterSubtree(IReadOnlyList<Transform> nodes)
        {
            if (nodes == null || nodes.Count == 0) return 0;

            if (_nextObjectId + nodes.Count - 1 > ushort.MaxValue)
            {
                WarnIdsExhausted();
                return 0;
            }

            foreach (Transform t in nodes)
            {
                if (t == null || _idByTransform.ContainsKey(t))
                {
                    Debug.LogError("MoodyBluesSessionManager.RegisterSubtree: the subtree contains a missing or already tracked transform.");
                    return 0;
                }
            }

            ushort rootId = 0;
            foreach (Transform t in nodes)
            {
                ushort id = RegisterTransform(t);
                if (rootId == 0) rootId = id;
            }

            return rootId;
        }

        /// <summary>
        /// For a just-spawned clone child: if its local transform differs from the template pose the
        /// receiver assumes for it, sends an absolute transform; either way its baseline becomes
        /// what the receiver now holds. Must be called right after the InstantiateObject that
        /// introduced it, so it shares that event's TimeStamp. Returns true if something was sent.
        /// </summary>
        public bool SendSpawnPoseIfDifferent(MoodyBluesStreamer streamer, ushort id, Vector3 assumedPosition, Quaternion assumedRotation, Vector3 assumedScale)
        {
            if (streamer == null) return false;
            if (!_transformById.TryGetValue(id, out Transform t) || t == null) return false;

            Vector3 position = t.localPosition;
            Quaternion rotation = t.localRotation;
            Vector3 scale = t.localScale;

            var assumed = new TrackedState { LastSentPosition = assumedPosition, LastSentRotation = assumedRotation, LastSentScale = assumedScale };

            bool changed =
                TransformEventDispatcher.HasPositionChanged(position, assumedPosition) ||
                TransformEventDispatcher.HasRotationChanged(rotation, assumedRotation) ||
                TransformEventDispatcher.HasScaleChanged(scale, assumedScale);
            if (!changed)
            {
                // The receiver holds the template pose; keep the baseline identical to it.
                SetBaseline(id, assumed);
                return false;
            }

            var current = new TrackedState { LastSentPosition = position, LastSentRotation = rotation, LastSentScale = scale };
            SetBaseline(id, SendAbsolute(streamer, id, current, assumed, out bool wrote));
            return wrote;
        }

        /// <summary>
        /// Sends <paramref name="current"/> as an absolute transform and returns the baseline the
        /// receiver now holds. <paramref name="previous"/> is what it held before; it is returned
        /// unchanged, and <paramref name="wrote"/> is false, if nothing could be written.
        /// </summary>
        private TrackedState SendAbsolute(MoodyBluesStreamer streamer, ushort id, in TrackedState current, in TrackedState previous, out bool wrote)
        {
            var data = new TransformData
            {
                ObjectId = id,
                SendTrue = true,
                PositionChanged = true,
                RotationChanged = true,
                ScaleChanged = true,
                currentPosition = current.LastSentPosition,
                currentRotation = current.LastSentRotation,
                currentScale = current.LastSentScale,

                // Populated even though SendTrue events are absolute: the encode result carries
                // the post-event baseline forward for any property the chosen event doesn't
                // happen to transmit, and it can only do that if it starts from real values.
                previousPosition = previous.LastSentPosition,
                previousRotation = previous.LastSentRotation,
                previousScale = previous.LastSentScale,
            };

            TransformEncodeResult encoded = streamer.EnqueueTransform(data);
            wrote = encoded.Wrote;
            if (!wrote) return previous;

            AccumulateEncodeDiagnostics(encoded, id);
            return TrackedState.From(encoded);
        }

        /// <summary>
        /// Sets an object's delta baseline, whether it is in the capture set yet or still pending
        /// (registered this frame, so its seed holds the values from before this event).
        /// </summary>
        private void SetBaseline(ushort id, TrackedState state)
        {
            if (_indexById.TryGetValue(id, out int index))
            {
                _states[index] = state;
                return;
            }

            for (int i = 0; i < _pendingRegistrations.Count; i++)
            {
                if (_pendingRegistrations[i].ObjectId != id) continue;
                _pendingRegistrations[i] = new PendingRegistration(id, _pendingRegistrations[i].Target, state);
                return;
            }
        }

        /// <summary>
        /// Assigns t a new, permanent ObjectID and queues it for per-tick sampling. Used for both
        /// the initial scene walk and runtime spawns (see ObjectEvents).
        /// The ID and every lookup are live immediately; only entry into the sampling arrays is
        /// deferred to the next capture tick.
        /// </summary>
        public ushort RegisterTransform(Transform t)
        {
            if (t == null)
            {
                Debug.LogError("MoodyBluesSessionManager.RegisterTransform: transform is null.");
                return 0;
            }

            if (_idByTransform.TryGetValue(t, out ushort existing))
            {
                Debug.LogWarning($"MoodyBluesSessionManager.RegisterTransform: '{t.name}' is already tracked as ObjectID {existing}.");
                return existing;
            }

            // Kept as int, not ushort, specifically so exhaustion is detectable: a ushort counter
            // wraps 65535 -> 0 silently, and 0 is the ring buffer's reserved skip marker, so a
            // spawn-heavy session would start emitting events that the accumulator reads as
            // padding. Refusing to allocate is recoverable; corrupting the stream is not.
            if (_nextObjectId > ushort.MaxValue)
            {
                WarnIdsExhausted();
                return 0;
            }

            ushort id = (ushort)_nextObjectId++;

            _idByTransform.Add(t, id);
            _transformById.Add(id, t);
            _registrationOrder.Add(id);

            // Seed the baseline now, not at drain time. The InstantiateObject event carries the transform as
            // of this instant, so the first delta has to diff against this value -- seeding a
            // frame later would diff against wherever the object had already moved to.
            _pendingRegistrations.Add(new PendingRegistration(id, t, TrackedState.FromTransform(t)));

            return id;
        }

        /// <summary>
        /// Stops tracking/sampling the given ObjectID. Does not destroy the GameObject, emit
        /// anything or free the ID for reuse (ObjectEvents.Destroying does the emitting).
        /// </summary>
        public bool UnregisterObject(ushort id)
        {
            if (!_transformById.TryGetValue(id, out Transform t)) return false;

            ForgetObject(id, t);

            // Array removal is deferred so the capture set stays stable for the whole tick. The
            // object may therefore still be sampled once more this tick, which is harmless: it is
            // about to be destroyed and its ID is never reused.
            _pendingUnregistrations.Add(id);
            return true;
        }

        /// <summary>
        /// Drops every identity lookup for an object that is gone or going: the ID tables and the
        /// spawn bookkeeping. <paramref name="t"/> may already be a destroyed wrapper; it is still
        /// the dictionary's key.
        /// </summary>
        private void ForgetObject(ushort id, Transform t)
        {
            _transformById.Remove(id);
            if ((object)t != null) _idByTransform.Remove(t);
            ForgetSpawn(id);
#if UNITY_EDITOR
            _expectedDeaths.Remove(id);
#endif
        }

        /// <summary>A virtual template node: it takes the next ObjectID but has no Transform.</summary>
        private ushort ReserveVirtualId()
        {
            if (_nextObjectId > ushort.MaxValue)
            {
                WarnIdsExhausted();
                return 0;
            }

            ushort id = (ushort)_nextObjectId++;
            _registrationOrder.Add(id);
            _virtualIds.Add(id);
            return id;
        }

        /// <summary>True for the ID of a prefab-library template node. It is never sampled or deleted.</summary>
        internal bool IsVirtualTemplateId(ushort id) => _virtualIds.Contains(id);

        public bool TryGetTransform(ushort id, out Transform transform)
        {
            if (_transformById.TryGetValue(id, out transform) && transform != null) return true;
            transform = null;
            return false;
        }

        public bool TryGetIdForTransform(Transform t, out ushort id)
        {
            if (_idByTransform.TryGetValue(t, out id)) return true;

            // An empty spawn whose Transform was just replaced keeps its ID until the next tick rebinds it.
            return _emptyOwners.Count > 0 && t != null && _emptyOwners.TryGetValue(t.gameObject, out id);
        }

        /// <summary>Number of Transform -> ObjectID entries. Equals the tracked count unless a dead key was left behind.</summary>
        internal int IdentityLookupCount => _idByTransform.Count;

        /// <summary>
        /// Immediately checks whether id's current transform differs from LastSent*, and if so sends
        /// an authoritative True* event and updates LastSent* to match. Call this right after
        /// reactivating an object that was hidden (see ObjectEvents.ActiveChanged) --
        /// hidden objects aren't sampled, so LastSent* is stale by definition. Sends nothing if
        /// nothing changed.
        /// </summary>
        public void ResyncTransformIfChanged(ushort id)
        {
            if (DataStreamer == null) return;

            // Not yet in the capture set means it was registered this frame and the pending queue
            // hasn't drained. Nothing to resync: the InstantiateObject event already carried this exact
            // transform, so the baseline is current.
            if (!_indexById.TryGetValue(id, out int index)) return;

            Transform t = _transforms[index];
            if (t == null) return;

            Vector3 position = t.localPosition;
            Quaternion rotation = t.localRotation;
            Vector3 scale = t.localScale;
            TrackedState last = _states[index];

            bool positionChanged = TransformEventDispatcher.HasPositionChanged(position, last.LastSentPosition);
            bool rotationChanged = TransformEventDispatcher.HasRotationChanged(rotation, last.LastSentRotation);
            bool scaleChanged = TransformEventDispatcher.HasScaleChanged(scale, last.LastSentScale);

            if (!positionChanged && !rotationChanged && !scaleChanged) return;

            var current = new TrackedState { LastSentPosition = position, LastSentRotation = rotation, LastSentScale = scale };
            _states[index] = SendAbsolute(DataStreamer, id, current, last, out _);
        }

        /// <summary>
        /// Rolls per-event encode diagnostics into session totals. These are reported in
        /// EndSession, so a tight quantization range shows up as a number rather than as motion
        /// that silently tops out.
        /// </summary>
        private void AccumulateEncodeDiagnostics(in TransformEncodeResult encoded, ushort objectId)
        {
            if (encoded.PromotedMask != 0)
            {
                _deltaPromotionCount++;
                if (!_warnedPromotion)
                {
                    _warnedPromotion = true;
                    Audit(AuditCategory.Tracking, AuditSeverity.Warning, "tracking:promotion",
                        "An object moved further in one tick than the delta range covers, so an absolute event was sent. Widen the delta ranges to save bytes.",
                        objectId: objectId);
                    Debug.LogWarning(
                        $"MoodyBluesSessionManager: ObjectID {objectId} moved further in one capture tick than the " +
                        "configured delta range covers, so an absolute event was sent instead. Correctness is " +
                        "preserved, but widening the delta ranges on MoodyBluesClientConfig will cut bytes. " +
                        "Reported once per recording; the total is in EndSession.");
                }
            }

            if (encoded.RotationWidened)
            {
                _rotationWidenCount++;
            }

            if (encoded.HardClamped)
            {
                _hardClampCount++;
                if (!_warnedHardClamp)
                {
                    _warnedHardClamp = true;
                    Audit(AuditCategory.Tracking, AuditSeverity.Error, "tracking:clamp",
                        "An object is outside the configured absolute position/scale range; its recorded transform is wrong. Raise positionRange/scaleMax.",
                        objectId: objectId);
                    Debug.LogError(
                        $"MoodyBluesSessionManager: ObjectID {objectId} is outside the configured absolute " +
                        "position/scale range, which no promotion can fix -- its recorded transform WILL be wrong. " +
                        "Raise positionRange/scaleMax on MoodyBluesClientConfig. Reported once per recording.");
                }
            }
        }

        /// <summary>
        /// Emits a ReparentObject for a tracked object and re-baselines it. Called by
        /// ObjectEvents.ParentChanged *after* the actual SetParent, so the local
        /// transform read here is already the recomputed one the receiver needs.
        /// </summary>
        public void EmitReparent(ushort id, ushort newParentObjectId)
        {
            if (DataStreamer == null) return;
            if (!_transformById.TryGetValue(id, out Transform t) || t == null) return;

            _sessionReparented.Add(id);

            // Re-baseline, or the first delta after the reparent would be measured against the
            // old parent's space.
            SetBaseline(id, WriteReparent(DataStreamer, id, t, newParentObjectId, stampTime: true));
        }

        /// <summary>
        /// Writes a ReparentObject and returns the delta baseline for the object. Under a parent
        /// that is not tracked (parent 0 while the transform has a real parent: only when
        /// ObjectEvents.TrackParent had to give up) the receiver puts it at the scene root, so the
        /// pose sent is the world pose; the baseline stays the local pose, because that is what the
        /// capture tick samples, and seeding the world pose would make the next tick send a jump.
        /// </summary>
        private TrackedState WriteReparent(MoodyBluesStreamer streamer, ushort id, Transform t, ushort parentId, bool stampTime)
        {
            bool world = parentId == 0 && t.parent != null;
            TransformEncodeResult encoded = world
                ? streamer.EnqueueReparentObject(id, 0, t.position, t.rotation, t.lossyScale, stampTime)
                : streamer.EnqueueReparentObject(id, parentId, t.localPosition, t.localRotation, t.localScale, stampTime);

            AccumulateEncodeDiagnostics(encoded, id);
            return world ? TrackedState.FromTransform(t) : TrackedState.From(encoded);
        }

        /// <summary>
        /// A spawn root's InstantiateObject was just written (live spawn): stores the pose the
        /// receiver decoded as its baseline, so the first delta is measured from what it holds and
        /// not from the true float, and counts a position/scale outside the configured range.
        /// </summary>
        internal void OnSpawnEncoded(ushort rootId, in TransformEncodeResult encoded, bool worldPose = false)
        {
            AccumulateEncodeDiagnostics(encoded, rootId);

            // A world pose was sent for an object the receiver holds at the scene root: the baseline
            // stays the local pose the capture tick samples (see WriteReparent).
            bool local = worldPose && _transformById.TryGetValue(rootId, out Transform t) && t != null;
            SetBaseline(rootId, local ? TrackedState.FromTransform(_transformById[rootId]) : TrackedState.From(encoded));
        }

        // ---- Shutdown -------------------------------------------------------------------------
        //
        // Recording always ends when the component goes away, in both recording modes, so a
        // session is never left open for the backend's inactivity timeout to clean up. These
        // paths stop synchronously (blocking for at most the 2 s close timeout) because Unity
        // tears the object down as soon as they return.

        private void OnApplicationQuit()
        {
            StopRecordingImmediate(Serializer.SessionEndReason.ApplicationQuit);
        }

        private void OnDisable()
        {
            // A component or GameObject being switched off is the host stopping the recording;
            // anything else reaching OnDisable is the scene being unloaded or the object destroyed.
            bool switchedOff = !enabled || !gameObject.activeInHierarchy;
            StopRecordingImmediate(switchedOff
                ? Serializer.SessionEndReason.StoppedByHost
                : Serializer.SessionEndReason.SceneUnloaded);
        }

        private void OnDestroy()
        {
            StopRecordingImmediate(Serializer.SessionEndReason.SceneUnloaded);
            _inert = true;

            _idByTransform.Clear();
            _transformById.Clear();
            ClearSpawnRegistry();
            _indexById.Clear();
            _pendingRegistrations.Clear();
            _pendingUnregistrations.Clear();
            DisposeCaptureSet();

            if (_defaultConfig != null)
            {
                Destroy(_defaultConfig);
                _defaultConfig = null;
            }

            if (Instance == this) Instance = null;
        }

        /// <summary>
        /// Native containers are not garbage collected -- without this Unity reports a leaked
        /// allocation on exiting play mode. Only OnDestroy calls it: the capture set outlives each
        /// individual recording.
        /// </summary>
        private void DisposeCaptureSet()
        {
            if (_transforms.isCreated) _transforms.Dispose();
            if (_states.IsCreated) _states.Dispose();
            if (_objectIds.IsCreated) _objectIds.Dispose();
            if (_sampled.IsCreated) _sampled.Dispose();
            if (_anyInvalid.IsCreated) _anyInvalid.Dispose();
        }
    }
}
