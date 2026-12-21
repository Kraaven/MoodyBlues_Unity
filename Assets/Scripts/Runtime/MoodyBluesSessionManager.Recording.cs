using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MoodyBlues
{
    /// <summary>Outcome of <see cref="MoodyBluesSessionManager.StopRecording"/>.</summary>
    public enum StopResult
    {
        /// <summary>Every recorded event, EndSession included, reached the backend and was stored.</summary>
        Completed,

        /// <summary>
        /// The recording ended but its tail may be missing (flush failed, close timed out, or the
        /// connection was already down). The backend marks the session as truncated.
        /// </summary>
        Incomplete,

        /// <summary>Nothing was recording, or the recording had not started yet and was cancelled.</summary>
        NotRecording,
    }

    /// <summary>
    /// Recording lifecycle: the public recording API and the start-of-recording snapshot. See Spec.md
    /// Sections 8.5 and 13.
    ///
    /// The scene's ObjectIDs and capture set live for the whole run of the scene. Each
    /// StartRecording opens a new backend session on top of them: a fresh handshake, a fresh
    /// connection, and a snapshot that brings the receiver from the scene's load-time state (what
    /// the scene export uploaded from the Editor describes) to the scene as it is right now. The
    /// running game never uploads the scene.
    /// </summary>
    public partial class MoodyBluesSessionManager
    {
        /// <summary>
        /// How long a starting recording has to reach the backend (handshake and WebSocket
        /// connect together). Past this the start fails and nothing is recorded.
        /// </summary>
        public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

        /// <summary>Logs held while a recording is starting. Further logs are dropped.</summary>
        private const int MaxLogsWhileStarting = 256;

        private enum RecordingPhase
        {
            Idle,

            /// <summary>StartRecording was called and the handshake is in flight.</summary>
            Handshaking,

            /// <summary>A streamer exists. It may still be connecting (see _startConfirmed).</summary>
            Streaming,
        }

        private RecordingPhase _phase = RecordingPhase.Idle;

        // Bumped whenever a recording ends or a start is abandoned, so async work belonging to an
        // older recording (a handshake still in flight, say) can tell it is stale and do nothing.
        private int _recordingGeneration;

        private DateTime _startDeadlineUtc;
        private bool _startConfirmed;
        private Action<bool> _onStarted;
        private readonly List<(LogLevel Level, LogColor Color, string Message)> _logsWhileStarting = new();

        // ---- Captured once, in Awake (see TryInitializeScene) ----------------------------------------
        // Set when the tick driver's Start has run: every other script's Start is done by then.
        private bool _startReached;
        private readonly List<Action> _callsBeforeStart = new();
        private string _sceneId;
        private string _sceneHash;
        /// <summary>
        /// Every object tracked when Start ran, as the scene export describes it. The snapshot
        /// compares the live scene against this, because it is what the backend starts each
        /// session from.
        /// </summary>
        private readonly Dictionary<ushort, LoadState> _loadStates = new();
        private ushort[] _loadOrder = Array.Empty<ushort>();

        private struct LoadState
        {
            public TrackedState Pose;
            public Transform Parent;
            public ushort TrackedAncestorId;
            public bool ActiveSelf;
        }

        /// <summary>True from StartRecording until the recording stops or fails to start.</summary>
        public bool IsRecording => _phase != RecordingPhase.Idle;

        // ---- Public API -------------------------------------------------------------------------

        /// <summary>
        /// Starts a new recording (a new backend session). Returns immediately; the handshake
        /// and the connection happen in the background.
        /// <paramref name="onStarted"/> is called on the main thread with true once the connection
        /// is open, or false if the backend could not be reached within <see cref="StartTimeout"/>,
        /// the start was cancelled by StopRecording, or a recording is already running.
        ///
        /// Recording time 0 is the moment the handshake completes. The first events of the
        /// session are a snapshot of every change since the scene loaded, so spawns, deletes and
        /// moves made while nothing was recording still appear in the replay.
        /// </summary>
        public void StartRecording(Action<bool> onStarted = null)
        {
            if (_inert)
            {
                Debug.LogError("MoodyBluesSessionManager.StartRecording: recording is disabled for this scene (see earlier errors).");
                InvokeCallback(onStarted, false);
                return;
            }

            if (!_startReached)
            {
                // Called before the tick driver's Start, which runs after every other script's
                // Start (see MoodyBluesTickDriver): recording waits until the scene has settled.
                _callsBeforeStart.Add(() => StartRecording(onStarted));
                return;
            }

            if (!isActiveAndEnabled)
            {
                Debug.LogError("MoodyBluesSessionManager.StartRecording: the component is disabled, so it cannot capture.");
                InvokeCallback(onStarted, false);
                return;
            }

            if (_phase != RecordingPhase.Idle)
            {
                Debug.LogWarning("MoodyBluesSessionManager.StartRecording: a recording is already running. Call StopRecording first.");
                InvokeCallback(onStarted, false);
                return;
            }

            int generation = ++_recordingGeneration;
            _phase = RecordingPhase.Handshaking;
            _startConfirmed = false;
            _onStarted = onStarted;
            _startDeadlineUtc = DateTime.UtcNow + StartTimeout;
            _logsWhileStarting.Clear();

            RunStartAsync(generation);
        }

        /// <summary>
        /// Ends the current recording without blocking. Writes EndSession, sends everything still
        /// buffered and closes the connection in the background. <paramref name="onDone"/> is
        /// called on the main thread once the backend has acknowledged the close (Completed), or
        /// when the tail could not be confirmed (Incomplete). A new recording may be started
        /// straight away; it does not wait for this one to finish closing.
        ///
        /// On Quest and mobile, call this from OnApplicationPause(true): the OS may kill a
        /// backgrounded app without OnApplicationQuit ever running.
        /// </summary>
        public void StopRecording(Action<StopResult> onDone = null)
        {
            if (_phase == RecordingPhase.Idle)
            {
                InvokeCallback(onDone, StopResult.NotRecording);
                return;
            }

            if (_phase == RecordingPhase.Handshaking || !_startConfirmed)
            {
                AbandonStart("StopRecording was called before the recording finished starting.", logAsError: false);
                InvokeCallback(onDone, StopResult.NotRecording);
                return;
            }

            MoodyBluesMaintenanceSystem maintenance = _maintenance;
            DetachRecording();

            // Once detached nothing else writes into this streamer, so EndAsync can write
            // EndSession now or, during a reconnect, once the connection is back.
            Task<bool> ending = maintenance.EndAsync(
                Serializer.SessionEndReason.StoppedByHost, _deltaPromotionCount, _rotationWidenCount, _hardClampCount);
            AwaitStop(ending, onDone);
        }

        // ---- Internal API -----------------------------------------------------------------------

        /// <summary>Entry point for <see cref="MoodyBluesLog"/>. Main thread only.</summary>
        internal void EnqueueLog(LogLevel level, LogColor color, string message)
        {
            if (_inert) return;

            switch (_phase)
            {
                case RecordingPhase.Handshaking:
                    if (_logsWhileStarting.Count < MaxLogsWhileStarting) _logsWhileStarting.Add((level, color, message));
                    break;

                case RecordingPhase.Streaming:
                    DataStreamer.EnqueueLog(level, color, message);
                    break;
            }
        }

        // ---- Lifecycle --------------------------------------------------------------------------

        /// <summary>
        /// Runs once, from the tick driver's Start: after every other script's Start. Runs the
        /// StartRecording calls queued until now and, in Start Recording on Load mode, starts.
        /// Everything that describes the scene "as loaded" (load-time state, scene hash) was
        /// captured earlier, in Awake (TryInitializeScene).
        ///
        /// The scene hash is the build-time content hash (SceneContentHash) combined with the
        /// structural hash of the scene as saved. Nothing is exported or uploaded here: the
        /// scene reaches the backend from the Editor (see MoodyBluesSceneExport).
        /// </summary>
        internal void OnDriverStart()
        {
            if (_startReached) return;
            _startReached = true;

            RunCallsBeforeStart();

            if (!_inert && config.RecordingMode == RecordingMode.StartOnLoad && _phase == RecordingPhase.Idle)
            {
                StartRecording();
            }
        }

        /// <summary>
        /// Runs everything queued while the recorder was not ready. With <c>_inert</c> set, each
        /// queued call reports failure through its callback.
        /// </summary>
        private void RunCallsBeforeStart()
        {
            List<Action> pending = new(_callsBeforeStart);
            _callsBeforeStart.Clear();
            foreach (Action call in pending) call();
        }

        private void CaptureLoadStates()
        {
            _loadStates.Clear();
            var order = new List<ushort>(_transformById.Count);

            // Registration order, which is ascending ObjectID order.
            foreach (ushort id in _registrationOrder)
            {
                if (!_transformById.TryGetValue(id, out Transform t) || t == null) continue;

                _loadStates[id] = new LoadState
                {
                    Pose = TrackedState.FromTransform(t),
                    Parent = t.parent,
                    TrackedAncestorId = FindTrackedAncestorId(t),
                    ActiveSelf = t.gameObject.activeSelf,
                };
                order.Add(id);
            }

            _loadOrder = order.ToArray();
        }

        private ushort FindTrackedAncestorId(Transform t)
        {
            for (Transform p = t.parent; p != null; p = p.parent)
            {
                if (_idByTransform.TryGetValue(p, out ushort id)) return id;
            }
            return 0;
        }

        private readonly SessionMetadata _metadata = new SessionMetadata();

        /// <summary>
        /// Sets a free-form label for the next session (max 100 characters; longer text is truncated
        /// with a warning, because the server rejects over-long values and would create no session).
        /// The label is read when the handshake is sent, so call this before <see cref="StartRecording"/>;
        /// a value set after the handshake applies to the next session, not the running one.
        /// </summary>
        public void SetLabel(string label) => _metadata.SetLabel(label);

        /// <summary>
        /// Adds a tag to the next session (max 20 tags of 40 characters; extra tags are dropped and
        /// long ones truncated, with a warning). Read when the handshake is sent, so call this before
        /// <see cref="StartRecording"/>; a tag added after the handshake applies to the next session.
        /// </summary>
        public void AddTag(string tag) => _metadata.AddTag(tag);

        /// <summary>Removes all tags set for upcoming sessions. Does not affect a running session.</summary>
        public void ClearTags() => _metadata.ClearTags();

        private async void RunStartAsync(int generation)
        {
            // async void: nothing awaits this, so everything is wrapped.
            try
            {
                var request = new HandshakeRequest
                {
                    sceneId = _sceneId,
                    sceneHash = _sceneHash,
                    sessionId = Guid.NewGuid().ToString(),
                };
                _metadata.ApplyTo(request);

                HandshakeResponse response = await MoodyBluesHttpClient.HandshakeAsync(
                    _connection, request, _startDeadlineUtc, () => generation != _recordingGeneration);

                if (generation != _recordingGeneration || this == null) return; // stopped meanwhile

                if (response == null)
                {
                    AbandonStart("MoodyBluesSessionManager: the handshake failed, so this recording was not started.", logAsError: true);
                    return;
                }

                // The stream token goes to this URL, so it must lead to the server the connection
                // string names, over the matching secure scheme.
                if (!_connection.TryValidateServerUrl(response.webSocketUrl, webSocket: true, out Uri webSocketUri, out string urlError))
                {
                    AbandonStart($"MoodyBluesSessionManager: refusing the backend's webSocketUrl, so no recording was started: {urlError}.", logAsError: true);
                    return;
                }

                if (response.sceneMissing) WarnSceneMissing();

                BeginStreaming(webSocketUri, response.streamToken);
            }
            catch (Exception ex)
            {
                if (generation == _recordingGeneration && this != null)
                {
                    AbandonStart($"MoodyBluesSessionManager: starting the recording failed unexpectedly - {ex}", logAsError: true);
                }
            }
        }

        /// <summary>
        /// Handshake done: create the transport, write the snapshot into its buffer, and start
        /// connecting. The buffer is sent once the socket opens, right after BeginSession.
        /// </summary>
        private void BeginStreaming(Uri webSocketUri, string streamToken)
        {
            // Everything registered or destroyed since the last tick must be in the capture set
            // before the snapshot walks it.
            DrainPendingMutations();
            if (_inert) return;

            // The snapshot reads every transform on the main thread, so destroyed ones must be gone
            // first (the per-tick path leaves that to the diff job).
            SweepDestroyedTransforms();
            if (_inert) return;

            var streamer = new MoodyBluesStreamer(webSocketUri, streamToken, captureHz, config.MessageSizeBytes);
            var maintenance = new MoodyBluesMaintenanceSystem(streamer);

            ResetSessionDiagnostics();
            WriteStartSnapshot(streamer);

            DataStreamer = streamer;
            _maintenance = maintenance;
            _phase = RecordingPhase.Streaming;
            _captureAccumulator = 0.0;
            _forceAbsoluteThisTick = false;

            foreach ((LogLevel level, LogColor color, string message) in _logsWhileStarting)
            {
                streamer.EnqueueLog(level, color, message);
            }
            _logsWhileStarting.Clear();

            maintenance.StartAsync(_startDeadlineUtc);
        }

        /// <summary>Called every frame from LateUpdate.</summary>
        private void UpdateRecordingLifecycle()
        {
            switch (_phase)
            {
                case RecordingPhase.Handshaking:
                    // The handshake client has its own deadline; this is the backstop.
                    if (DateTime.UtcNow > _startDeadlineUtc + TimeSpan.FromSeconds(5))
                    {
                        AbandonStart("MoodyBluesSessionManager: could not reach the backend within the start timeout.", logAsError: true);
                    }
                    break;

                case RecordingPhase.Streaming when !_startConfirmed:
                    if (DataStreamer.State == RecordingState.Recording)
                    {
                        _startConfirmed = true;
                        Action<bool> callback = _onStarted;
                        _onStarted = null;
                        InvokeCallback(callback, true);
                    }
                    else if (DataStreamer.State == RecordingState.Failed || DateTime.UtcNow > _startDeadlineUtc)
                    {
                        AbandonStart("MoodyBluesSessionManager: could not connect to the backend within the start timeout.", logAsError: true);
                    }
                    break;

                case RecordingPhase.Streaming:
                    if (_restartArmed)
                    {
                        // Armed by a resume. Disarmed again once the connection was seen to drop and
                        // come back: then nothing was lost and there is nothing to restart.
                        if (DataStreamer.State == RecordingState.Reconnecting) _restartSawReconnect = true;
                        else if (DataStreamer.State == RecordingState.Recording && _restartSawReconnect) _restartArmed = false;
                    }

                    if (DataStreamer.State == RecordingState.Failed)
                    {
                        // The streamer or the maintenance system has already logged why. A server
                        // close that ended the recording (limit, storage, pause) says so itself.
                        bool endedByServer = DataStreamer.IsTerminal;
                        if (!endedByServer)
                        {
                            Debug.LogError("MoodyBluesSessionManager: the connection was lost and could not be re-established. This recording has ended.");
                        }

                        // After a resume, failing to get the old session back usually means the server
                        // sealed it while the app slept: start a fresh one, once. Never after the
                        // server ended the recording on purpose.
                        bool restart = _restartArmed && (!endedByServer || DataStreamer.SessionSealed);

                        MoodyBluesMaintenanceSystem maintenance = _maintenance;
                        DetachRecording();
                        maintenance.Abort();

                        if (restart)
                        {
                            Debug.LogWarning("MoodyBluesSessionManager: the previous session could not be resumed after the app returned; starting a new recording.");
                            StartRecording();
                        }
                    }
                    break;
            }
        }

        // ---- Pause (mobile, headset) ------------------------------------------------------------

        // Set on resume when the project records from load: if the old session cannot be got back,
        // one new recording is started. Consumed by that attempt, so it can never loop.
        private bool _restartArmed;
        private bool _restartSawReconnect;

        /// <summary>
        /// Backgrounding: send the buffered tail now, within a short bound, because the OS may
        /// suspend the process before an asynchronous send completes. Resuming: check the connection
        /// at once (a socket that died while suspended still reads as open until something is sent
        /// on it) and let a retry in progress start its window from now.
        /// </summary>
        private void OnApplicationPause(bool paused)
        {
            if (_inert || _phase != RecordingPhase.Streaming || !_startConfirmed || _maintenance == null) return;

            if (paused)
            {
                _maintenance.OnPaused();
                return;
            }

            _restartArmed = config.RecordingMode == RecordingMode.StartOnLoad;
            _restartSawReconnect = false;
            _maintenance.OnResumed(Time.timeAsDouble);
        }

        /// <summary>Gives up on a recording that has not finished starting.</summary>
        private void AbandonStart(string message, bool logAsError)
        {
            if (logAsError) Debug.LogError(message);
            else Debug.Log($"MoodyBluesSessionManager: {message}");

            MoodyBluesMaintenanceSystem maintenance = _maintenance;
            Action<bool> callback = _onStarted;
            _onStarted = null;

            DetachRecording();
            maintenance?.Abort();

            InvokeCallback(callback, false);
        }

        /// <summary>
        /// Synchronous stop for OnDisable/OnDestroy/OnApplicationQuit, where Unity will not wait for
        /// anything asynchronous. Blocks for at most the close timeout.
        /// </summary>
        private void StopRecordingImmediate(Serializer.SessionEndReason reason)
        {
            if (_phase == RecordingPhase.Idle) return;

            if (_phase == RecordingPhase.Handshaking || !_startConfirmed)
            {
                AbandonStart("the recorder was disabled or destroyed before the recording finished starting.", logAsError: false);
                return;
            }

            MoodyBluesMaintenanceSystem maintenance = _maintenance;
            DetachRecording();
            maintenance.End(reason, _deltaPromotionCount, _rotationWidenCount, _hardClampCount);
        }

        /// <summary>
        /// Unrecoverable client-side error: end any recording and stop recording for this run.
        /// </summary>
        private void FailFatally(Serializer.SessionEndReason reason)
        {
            StopRecordingImmediate(reason);
            _inert = true;
        }

        /// <summary>Returns to Idle. The caller owns the detached maintenance system.</summary>
        private void DetachRecording()
        {
            _recordingGeneration++;
            _phase = RecordingPhase.Idle;
            _startConfirmed = false;
            _restartArmed = false;
            DataStreamer = null;
            _maintenance = null;
            _logsWhileStarting.Clear();
        }

        private void ResetSessionDiagnostics()
        {
            _deltaPromotionCount = 0;
            _rotationWidenCount = 0;
            _hardClampCount = 0;
            _warnedPromotion = false;
            _warnedHardClamp = false;
            _sessionReparented.Clear();
            _sessionDeleted.Clear();
            _sessionVisibility.Clear();
        }

        // ---- Start-of-recording snapshot ------------------------------------------------------

        /// <summary>
        /// Writes the events that take the receiver from the scene as exported (its state at
        /// Start) to the scene as it is now. Every event shares one TimeStamp, which becomes the
        /// session's time 0. In order:
        ///
        /// 1. InstantiateObject for every live spawn, ascending ObjectID. A spawn whose parent is
        ///    a later spawn is created at the root in world space and reparented in step 2.
        /// 2. ReparentObject for those spawns, and for every surviving object whose parent changed.
        /// 3. DeleteObject for load-time objects that no longer exist (topmost only; the receiver
        ///    cascades to descendants) and for spawn children destroyed while idle. Virtual
        ///    template IDs are not load-time objects: never deleted.
        /// 4. TrueTransform for load-time objects that moved.
        /// 5. Show/Hide for load-time objects whose active state changed; Hide for inactive spawns.
        ///
        /// Reparents come before deletes because the receiver's DeleteObject cascades through its
        /// own idea of the hierarchy (SessionReconstructor.OnDelete: every live object whose parent
        /// chain reaches the deleted one). A survivor that user code detached from a folder before
        /// the folder was destroyed (DetachChildren(); Destroy(folder)) still hangs under that
        /// folder there until its reparent arrives, and would die with it. Spawns come first because
        /// a reparent may target one. Dead objects need no reparent: the receiver never changes the
        /// parent of a dead object, so deleting the topmost dead load-time ancestor reaches them
        /// all, whatever was detached before.
        ///
        /// Afterwards every object's baseline is what the receiver now holds: the encoded values
        /// for objects that were sent, the load-time pose for objects that were not.
        /// </summary>
        internal void WriteStartSnapshot(MoodyBluesStreamer streamer)
        {
            EnsureParentsTracked();
            streamer.EnqueueTimeStamp(Time.timeAsDouble);

            var baselines = new Dictionary<ushort, TrackedState>(_transformById.Count);

            // 1. Spawns. A spawned subtree is one InstantiateObject for its root; the receiver creates
            // the children from the template (ObjectIDs root + 1 ...), so they are skipped here and
            // described right after their root.
            var emittedRoots = new List<ushort>();
            var deferredReparents = new List<(ushort Id, ushort ParentId)>();
            var deadParts = new List<ushort>();
            WriteSpawns(streamer, baselines, emittedRoots, deferredReparents, deadParts, describePose: true);

            // 2. Reparents: the spawns waiting for a later spawn, then every surviving load-time object
            // whose parent changed. Before any delete (see the summary).
            foreach ((ushort id, ushort parentId) in deferredReparents)
            {
                baselines[id] = WriteReparent(streamer, id, _transformById[id], parentId, stampTime: false);
                _sessionReparented.Add(id);
            }

            foreach (ushort id in _loadOrder)
            {
                if (!TryGetTransform(id, out Transform t)) continue;

                LoadState load = _loadStates[id];
                // Reference comparison on purpose: Unity's == treats a destroyed object as null, so a
                // survivor detached to the root from a folder that has since been destroyed would
                // look like it never moved.
                if (ReferenceEquals(t.parent, load.Parent)) continue;

                ushort parentId = 0;
                if (t.parent != null) TryGetIdForTransform(t.parent, out parentId);

                baselines[id] = WriteReparent(streamer, id, t, parentId, stampTime: false);
                _sessionReparented.Add(id);
            }

            // 3. Deletes. A dead object whose load-time ancestor is also dead is covered by that
            // ancestor's delete: the receiver still has it under that ancestor, because nothing ever
            // reparents a dead object.
            foreach (ushort id in _loadOrder)
            {
                if (IsAlive(id)) continue;

                ushort ancestor = _loadStates[id].TrackedAncestorId;
                if (ancestor != 0 && _loadStates.ContainsKey(ancestor) && !IsAlive(ancestor)) continue;

                EmitDelete(streamer, id, stampTime: false);
            }

            // Spawn children destroyed while idle. Deleting an already-deleted child is a no-op on the
            // receiver.
            foreach (ushort id in deadParts)
            {
                EmitDelete(streamer, id, stampTime: false);
            }

            // 4. Moves.
            foreach (ushort id in _loadOrder)
            {
                if (baselines.ContainsKey(id)) continue; // reparented: that event carried the pose
                if (!TryGetTransform(id, out Transform t)) continue;

                TrackedState load = _loadStates[id].Pose;
                Vector3 position = t.localPosition;
                Quaternion rotation = t.localRotation;
                Vector3 scale = t.localScale;

                bool moved =
                    TransformEventDispatcher.HasPositionChanged(position, load.LastSentPosition) ||
                    TransformEventDispatcher.HasRotationChanged(rotation, load.LastSentRotation) ||
                    TransformEventDispatcher.HasScaleChanged(scale, load.LastSentScale);

                if (!moved)
                {
                    baselines[id] = load;
                    continue;
                }

                baselines[id] = SendAbsolute(streamer, id, new TrackedState
                {
                    LastSentPosition = position,
                    LastSentRotation = rotation,
                    LastSentScale = scale,
                }, load, out _);
            }

            // 5. Visibility.
            foreach (ushort id in _loadOrder)
            {
                if (!TryGetTransform(id, out Transform t)) continue;

                bool active = t.gameObject.activeSelf;
                if (active == _loadStates[id].ActiveSelf) continue;

                if (active) streamer.EnqueueShowObject(id, stampTime: false);
                else streamer.EnqueueHideObject(id, stampTime: false);
                _sessionVisibility.Add(id);
            }

            foreach (ushort id in emittedRoots)
            {
                if (_transformById[id].gameObject.activeSelf) continue;
                streamer.EnqueueHideObject(id, stampTime: false);
                _sessionVisibility.Add(id);
            }

            // Baselines.
            foreach (KeyValuePair<ushort, TrackedState> entry in baselines)
            {
                if (_indexById.TryGetValue(entry.Key, out int index)) _states[index] = entry.Value;
            }
        }

        /// <summary>
        /// Registers every untracked parent of a tracked object as a spawn of the empty template,
        /// the same thing the live hooks do (ObjectEvents.TrackParent), so a recording started
        /// later describes the scene exactly as a live one did. Reparents done behind the hooks
        /// are caught here. Registers only; WriteSpawns writes the events.
        /// </summary>
        private void EnsureParentsTracked()
        {
            if (_emptyTemplate == null) return;

            var tracked = new List<Transform>(_transformById.Count);
            foreach (KeyValuePair<ushort, Transform> entry in _transformById)
            {
                if (entry.Value != null) tracked.Add(entry.Value);
            }

            foreach (Transform t in tracked)
            {
                if (t != null) ObjectEvents.TrackParent(this, t.parent, emit: false, out _);
            }

            // The new spawns are pending: the snapshot sets baselines on the capture set.
            DrainPendingMutations();
        }

        /// <summary>
        /// Instantiates every live spawn, ascending ObjectID (see the snapshot's step 1). With
        /// <paramref name="describePose"/> the spawn children's poses and visibility are described
        /// too; the reconnect re-send leaves that to the transform resync and its own visibility pass.
        /// </summary>
        private void WriteSpawns(
            MoodyBluesStreamer streamer,
            Dictionary<ushort, TrackedState> baselines,
            List<ushort> emittedRoots,
            List<(ushort Id, ushort ParentId)> deferredReparents,
            List<ushort> deadParts,
            bool describePose)
        {
            var spawnIds = new List<ushort>();
            foreach (KeyValuePair<ushort, Transform> entry in _transformById)
            {
                if (entry.Value == null || _loadStates.ContainsKey(entry.Key)) continue;
                if (IsSpawnPart(entry.Key)) continue;
                spawnIds.Add(entry.Key);
            }
            spawnIds.Sort();

            var emittedSpawns = new HashSet<ushort>();
            bool warnedUnknownSpawn = false;

            foreach (ushort id in spawnIds)
            {
                Transform t = _transformById[id];

                if (!TryGetSpawnTemplateId(id, out ushort templateId))
                {
                    if (!warnedUnknownSpawn)
                    {
                        warnedUnknownSpawn = true;
                        Debug.LogWarning(
                            $"MoodyBluesSessionManager: ObjectID {id} ('{t.name}') was registered at runtime without " +
                            "the recorder knowing (it is not a library prefab clone), so the snapshot cannot say what to spawn. " +
                            "It will be missing from this replay. Reported once per recording.");
                    }
                    continue;
                }

                ushort parentId = 0;
                bool deferParent = false;
                ushort trackedParent = 0;
                if (t.parent != null && TryGetIdForTransform(t.parent, out trackedParent))
                {
                    if (_loadStates.ContainsKey(trackedParent) || emittedSpawns.Contains(trackedParent)) parentId = trackedParent;
                    else deferParent = true;
                }

                TransformEncodeResult encoded;
                bool localPoseSent = true;
                if (parentId == 0)
                {
                    // At the root on the receiver, so the pose has to be in world space. For a spawn
                    // under a parent that is tracked this only happens when the parent is spawned
                    // later (deferParent); otherwise only when the parent could not be tracked.
                    encoded = streamer.EnqueueInstantiateObject(id, templateId, 0, t.position, t.rotation, t.lossyScale, stampTime: false);
                    localPoseSent = t.parent == null;
                }
                else
                {
                    encoded = streamer.EnqueueInstantiateObject(id, templateId, parentId, t.localPosition, t.localRotation, t.localScale, stampTime: false);
                }

                AccumulateEncodeDiagnostics(encoded, id);

                emittedSpawns.Add(id);
                emittedRoots.Add(id);

                // What the receiver decoded, not the true float. The exception is a spawn sent in
                // world space (under a parent that could not be tracked, see EnsureParentsTracked):
                // the capture tick samples local space, so its baseline is the true local pose.
                baselines[id] = localPoseSent ? TrackedState.From(encoded) : TrackedState.FromTransform(t);
                if (deferParent) deferredReparents.Add((id, trackedParent));

                DescribeSpawnPartsForSnapshot(streamer, id, emittedSpawns, deferredReparents, deadParts, describePose);
            }
        }

        // ---- Session state events, kept for a reconnect ----------------------------------------
        //
        // A completed send is not a delivered one, so after a reconnect the lifecycle events that
        // changed state are sent again from the current scene. Only events the receiver applies as
        // idempotent state are repeated (SessionReconstructor): OnReparent sets parent and pose,
        // OnDelete ignores an already-dead object, OnShow/OnHide set visibility, and OnInstantiate
        // ignores a repeat of a known id and template whole (a spawn the server never got is created),
        // so spawns are repeated too, with their pose left to the reparent that follows.

        private readonly HashSet<ushort> _sessionReparented = new();
        private readonly HashSet<ushort> _sessionDeleted = new();
        private readonly HashSet<ushort> _sessionVisibility = new();

        /// <summary>Notes that a Show/Hide was emitted for the object this session. Only while recording.</summary>
        internal void NoteVisibility(ushort id)
        {
            if (DataStreamer != null) _sessionVisibility.Add(id);
        }

        /// <summary>Emits a DeleteObject to the running recording (if any) and remembers it for a reconnect.</summary>
        internal void EmitDelete(ushort id, bool stampTime = true)
        {
            if (DataStreamer != null) EmitDelete(DataStreamer, id, stampTime);
        }

        private void EmitDelete(MoodyBluesStreamer streamer, ushort id, bool stampTime)
        {
            streamer.EnqueueDeleteObject(id, stampTime);
            _sessionDeleted.Add(id);
        }

        /// <summary>
        /// After a reconnect: the session's start snapshot again, restated from the scene as it is
        /// now, in the snapshot's order (spawns, reparents, deletes, visibility). The receiver
        /// treats every one of these as a repeat or a restatement: a repeated InstantiateObject of a
        /// known ID and template is ignored whole, Reparent/Show/Hide set state, Delete of a dead
        /// object is a no-op. Unlike the snapshot it also repeats what happened since: each live
        /// spawn's parent (the ignored spawn applies none), explicit visibility for every spawn and
        /// every object whose visibility changed this session, and the deletes announced this
        /// session (spawns that died during the outage included). The transform resync follows in the
        /// same tick. Nothing here touches the session's time base.
        /// </summary>
        private void ResendSessionState(MoodyBluesStreamer streamer)
        {
            EnsureParentsTracked();
            streamer.EnqueueTimeStamp(Time.timeAsDouble);

            // Spawns. A spawn the receiver never got is created now (at its current pose);
            // one it has is ignored.
            var emittedRoots = new List<ushort>();
            var deferredReparents = new List<(ushort Id, ushort ParentId)>();
            WriteSpawns(streamer, new Dictionary<ushort, TrackedState>(), emittedRoots, deferredReparents, new List<ushort>(), describePose: false);

            // Reparents: every live spawn root and part (a repeated spawn applies neither parent nor
            // pose), then everything reparented this session.
            var reparent = new HashSet<ushort>(_sessionReparented);
            foreach (ushort id in emittedRoots) reparent.Add(id);
            foreach ((ushort id, ushort _) in deferredReparents) reparent.Add(id);
            var spawnNodes = new List<ushort>(emittedRoots);
            foreach (ushort root in emittedRoots)
            {
                if (!TryGetSpawnSubtree(root, out SceneWalk.Node[] nodes)) continue;
                for (int i = 1; i < nodes.Length; i++) spawnNodes.Add((ushort)(root + i));
            }

            foreach (ushort id in reparent)
            {
                if (!TryGetTransform(id, out Transform t)) continue;

                ushort parentId = 0;
                if (t.parent != null) TryGetIdForTransform(t.parent, out parentId);

                SetBaseline(id, WriteReparent(streamer, id, t, parentId, stampTime: false));
            }

            foreach (ushort id in _sessionDeleted)
            {
                streamer.EnqueueDeleteObject(id, stampTime: false);
            }

            var visibility = new HashSet<ushort>(_sessionVisibility);
            foreach (ushort id in spawnNodes) visibility.Add(id);
            foreach (ushort id in visibility)
            {
                if (!TryGetTransform(id, out Transform t)) continue;

                if (t.gameObject.activeSelf) streamer.EnqueueShowObject(id, stampTime: false);
                else streamer.EnqueueHideObject(id, stampTime: false);
            }
        }

        internal void ResendSessionStateForTests(MoodyBluesStreamer streamer) => ResendSessionState(streamer);

        private bool IsAlive(ushort id) => _transformById.TryGetValue(id, out Transform t) && t != null;

        /// <summary>
        /// Snapshot step for a just-written spawn root: the children's pose and visibility (where
        /// they differ from the template), and, for children reparented or destroyed while nothing
        /// was recording, the reparent (deferred to step 3) or delete (after step 3) that brings
        /// the receiver's template-built copy in line.
        /// </summary>
        private void DescribeSpawnPartsForSnapshot(
            MoodyBluesStreamer streamer,
            ushort rootId,
            HashSet<ushort> emittedSpawns,
            List<(ushort Id, ushort ParentId)> deferredReparents,
            List<ushort> deadParts,
            bool describePose)
        {
            if (!TryGetSpawnSubtree(rootId, out SceneWalk.Node[] nodes)) return;

            if (describePose) DescribeSpawnParts(streamer, rootId);

            for (int i = 1; i < nodes.Length; i++)
            {
                var id = (ushort)(rootId + i);
                if (!TryGetTransform(id, out Transform t))
                {
                    deadParts.Add(id);
                    continue;
                }

                emittedSpawns.Add(id);

                var templateParentId = (ushort)(rootId + nodes[i].Parent);
                ushort parentId = 0;
                if (t.parent != null) TryGetIdForTransform(t.parent, out parentId);
                if (parentId != templateParentId) deferredReparents.Add((id, parentId));
            }
        }

        /// <summary>
        /// The server has no copy of this scene version. Recording carries on; the replay waits for
        /// the upload, which only the Editor can do.
        /// </summary>
        private void WarnSceneMissing()
        {
            Debug.LogWarning(
                $"MoodyBluesSessionManager: the server has no copy of this version of scene '{SceneManager.GetActiveScene().name}'. " +
                "Upload it from the Unity Editor (MoodyBlues > Upload Pending Exports, or build with the upload key configured). " +
                "This recording is kept and replays once the scene arrives.");
        }

        private static async void AwaitStop(Task<bool> ending, Action<StopResult> onDone)
        {
            StopResult result;
            try
            {
                result = await ending ? StopResult.Completed : StopResult.Incomplete;
            }
            catch (Exception ex)
            {
                Debug.LogError($"MoodyBluesSessionManager: stopping the recording failed unexpectedly - {ex}");
                result = StopResult.Incomplete;
            }

            InvokeCallback(onDone, result);
        }

        /// <summary>Calls a user callback without letting its exception break the recorder.</summary>
        private static void InvokeCallback<T>(Action<T> callback, T value)
        {
            if (callback == null) return;
            try
            {
                callback(value);
            }
            catch (Exception ex)
            {
                Debug.LogError($"MoodyBluesSessionManager: a callback threw - {ex}");
            }
        }
    }
}
