using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MoodyBlues.EditorTools.RuntimeProfiler
{
    /// <summary>What the profiler's own polling cost, in milliseconds per frame.</summary>
    internal struct PollCosts
    {
        public double HierarchyMs;
        public double ActiveMs;
        public double MovementMs;
        public double TotalMs => HierarchyMs + ActiveMs + MovementMs;
    }

    /// <summary>
    /// Finds what the recording does not capture, by looking at the live scene once per frame
    /// AFTER the capture tick and comparing it with what the recorder believes. It only reports,
    /// never repairs: repairing would make an Editor recording look right while builds are wrong.
    ///
    /// Plain class, no Editor window or static state, so tests drive it directly: Bind it to a
    /// session manager, feed it <see cref="OnAuditEntry"/> and <see cref="OnHook"/> (the profiler
    /// wires those to MoodyBluesAudit), then call <see cref="Poll"/> once per frame.
    ///
    /// Three polls:
    /// - Hierarchy: new untracked objects, tracked objects destroyed or reparented behind the
    ///   hooks, Transforms replaced by RectTransforms.
    /// - Active: activeSelf of every tracked object against the last state the hooks reported.
    /// - Movement: each tracked object's real pose against the recorder's baseline, out-of-range
    ///   values, and untracked renderers that move.
    ///
    /// Creation is found with a cheap gate: Transform.hierarchyCount of every scene root against
    /// the count last seen, adjusted by what the hooks announced (a hooked spawn or destroy moves
    /// the expected count). Only a root whose count differs from the expectation is walked. Limit:
    /// an unhooked creation that is cancelled in the SAME frame by an unhooked destroy under the same
    /// root leaves the count unchanged and is missed (a tracked object that disappears this way is
    /// still caught, and its root is rescanned).
    ///
    /// Two ways to start. <see cref="BindAtSceneStart"/> is called from the session manager's own
    /// Awake, so the baseline is the recorder's scene walk and everything the scene's scripts do in
    /// Awake, OnEnable and Start is audited (the first root scan runs in the first poll, with
    /// reporting). <see cref="Bind"/> is for switching auditing on mid-play: the baseline is "now",
    /// and nothing that already happened is reported.
    /// </summary>
    internal sealed class RuntimeAuditor
    {
        /// <summary>Capture ticks an object has to stay off its baseline, at rest, before it counts as drift.</summary>
        public const int DriftTicks = 3;

        private const string DdolSceneName = "DontDestroyOnLoad";
        private const int MaxWatched = 128;

        private struct TrackedInfo
        {
            public Transform T;
            public GameObject Go;
            public Transform Parent;
            public Transform Root;
            public string Name;
            public bool Active;
            public bool Dead;
            public bool OutOfRange;
            public bool DriftReported;
            public byte Strikes;
            public Vector3 Pos;
            public Quaternion Rot;
            public Vector3 Scale;
        }

        private sealed class SceneCache
        {
            public Scene Scene;
            public int Stamp;
            public bool Recorded;
            public bool Ddol;
            public int RootCountSeen;
            public readonly List<Transform> Roots = new();
            public readonly List<int> Counts = new();
            public readonly Dictionary<Transform, int> Index = new();
        }

        private struct Gone
        {
            public GameObject Go;
            public Transform T;
            public Transform Root;
            public int Count;
        }

        private struct Watched
        {
            public Transform T;
            public Vector3 Pos;
            public Quaternion Rot;
            public bool Reported;
        }

        private readonly Action<Finding> _sink;
        private MoodyBluesSessionManager _session;
        private Scene _recordedScene;
        private GameObject _probe;
        private Scene _ddol;
        private int _stamp;
        private int _lastJudgedTick;
        private bool _firstScanPending;
        private bool _firstScan;

        private TrackedInfo[] _info = new TrackedInfo[256];
        private readonly List<SceneCache> _caches = new();
        private readonly HashSet<Transform> _known = new();
        private readonly HashSet<Transform> _covered = new();
        private readonly List<Gone> _gone = new();
        private readonly List<Watched> _watched = new();

        // Reused buffers: nothing here allocates once warm.
        private readonly List<GameObject> _rootBuf = new();
        private readonly List<Transform> _tmpRoots = new();
        private readonly List<int> _tmpCounts = new();
        private readonly List<int> _removeIdx = new();
        private readonly List<Transform> _transformBuf = new();
        private readonly Stack<(Transform T, bool ParentUntracked)> _stack = new();

        private PollCosts _last;
        private PollCosts _average;

        public RuntimeAuditor(Action<Finding> sink) => _sink = sink ?? throw new ArgumentNullException(nameof(sink));

        public bool IsBound => _session != null;

        /// <summary>True if auditing was switched on after the scene started, so the baseline is "then" rather than the scene walk.</summary>
        public bool StartedMidPlay { get; private set; }
        public bool IsBoundTo(MoodyBluesSessionManager session) => _session == session && session != null;

        /// <summary>The profiler's cost for the last frame polled.</summary>
        public PollCosts LastCosts => _last;

        /// <summary>The same, smoothed over recent frames.</summary>
        public PollCosts AverageCosts => _average;

        /// <summary>Hierarchy roots currently watched, over all scenes (for the cost figures).</summary>
        public int WatchedRootCount
        {
            get
            {
                int n = 0;
                foreach (SceneCache c in _caches) n += c.Roots.Count;
                return n;
            }
        }

        private bool Recording => _session != null && _session.Streamer != null;

        // ---- Lifecycle ------------------------------------------------------------------------

        /// <summary>
        /// Starts auditing <paramref name="session"/>. Everything that already exists or has
        /// already happened becomes the baseline: nothing of it is reported.
        /// </summary>
        public void Bind(MoodyBluesSessionManager session)
        {
            Unbind();
            if (session == null) return;

            StartedMidPlay = true;
            _session = session;
            _recordedScene = session.gameObject.scene;
            _lastJudgedTick = session.CaptureTickCount;
            EnsureProbe();
            FillAllTracked();
            RefreshScenes(report: false);
        }

        /// <summary>
        /// Starts auditing from inside the session manager's Awake. What the recorder just walked is
        /// the baseline; the first poll scans the scene's roots WITH reporting (a scene is not loaded
        /// yet during Awake, so it cannot be scanned now), and only the recorded scene reports.
        /// </summary>
        public void BindAtSceneStart(MoodyBluesSessionManager session)
        {
            Unbind();
            if (session == null) return;

            StartedMidPlay = false;
            _session = session;
            _recordedScene = session.gameObject.scene;
            _lastJudgedTick = session.CaptureTickCount;
            FillAllTracked();
            _firstScanPending = true;
        }

        // A hidden object in DontDestroyOnLoad is the only way to reach that scene's roots. It is
        // never tracked and the recorder has already walked the scene when it is made; gone with Unbind.
        private void EnsureProbe()
        {
            if (_probe == null)
            {
                _probe = new GameObject("MoodyBlues Profiler Probe") { hideFlags = HideFlags.HideAndDontSave };
                Object.DontDestroyOnLoad(_probe);
            }

            _ddol = _probe.scene;
            _known.Add(_probe.transform);
        }

        public void Unbind()
        {
            _session = null;
            _firstScanPending = false;
            _firstScan = false;
            _caches.Clear();
            _known.Clear();
            _covered.Clear();
            _gone.Clear();
            _watched.Clear();
            Array.Clear(_info, 0, _info.Length);
            if (_probe != null) Object.DestroyImmediate(_probe);
            _probe = null;
            _ddol = default;
            _last = default;
            _average = default;
        }

        private void FillAllTracked()
        {
            Dictionary<ushort, Transform>.Enumerator e = _session.EnumerateTracked();
            while (e.MoveNext())
            {
                if (e.Current.Value == null)
                {
                    Info(e.Current.Key).Dead = true; // already gone: part of the baseline
                    continue;
                }

                Fill(ref Info(e.Current.Key), e.Current.Value);
            }
        }

        private ref TrackedInfo Info(ushort id)
        {
            if (id >= _info.Length) Array.Resize(ref _info, Math.Max(id + 1, _info.Length * 2));
            return ref _info[id];
        }

        private void Fill(ref TrackedInfo info, Transform t)
        {
            info.T = t;
            info.Go = t.gameObject;
            info.Parent = t.parent;
            info.Root = t.root;
            info.Name = info.Go.name;
            info.Active = info.Go.activeSelf;
            info.Dead = false;
            info.OutOfRange = false;
            info.DriftReported = false;
            info.Strikes = 0;
            info.Pos = t.localPosition;
            info.Rot = t.localRotation;
            info.Scale = t.localScale;
        }

        // ---- Inputs from the recorder ---------------------------------------------------------

        /// <summary>The recorder's own audit reports. Turns them into findings, and learns what they already cover.</summary>
        public void OnAuditEntry(AuditEntry e)
        {
            if (_session == null) return;

            Transform target = TransformOf(e.Target);
            if (target != null && target.gameObject == _probe) return;

            // A reported creation covers the whole created subtree: the hierarchy poll must not
            // report it a second time, nor each of its children.
            if (target != null && (e.Category == AuditCategory.Created || e.Key.StartsWith("tracking:structure", StringComparison.Ordinal)))
            {
                _covered.Add(target);
            }

            if (e.Key == "destroyed:unhooked" && e.ObjectId != 0)
            {
                // The sweep noticed a tracked transform die. Whether the GameObject died too decides what this is.
                ref TrackedInfo info = ref Info(e.ObjectId);
                if (info.Dead) return; // the poll already reported it
                info.Dead = true;
                ReportGone(e.ObjectId, ref info);
                return;
            }

            if (e.Key == "destroyed:scheduled" && e.ObjectId != 0) Info(e.ObjectId).Dead = true;

            if (e.Key == "tracking:clamp" && e.ObjectId != 0)
            {
                // The recorder's once-per-recording clamp note: this poll reports the same cause per object, with a path.
                ref TrackedInfo clamped = ref Info(e.ObjectId);
                if (clamped.T != null && !clamped.OutOfRange)
                {
                    clamped.OutOfRange = true;
                    ReportOutOfRange(e.ObjectId, clamped.T, clamped.T.localPosition, clamped.T.localScale);
                }

                return;
            }

            _sink(new Finding
            {
                Category = Map(e.Category),
                Severity = e.Severity,
                Key = e.Key,
                Title = ProfilerAdvice.TitleFor(Map(e.Category), e.Key),
                Message = e.Message,
                ObjectPath = e.ObjectPath,
                Target = e.Target,
                ObjectId = e.ObjectId,
                Frame = e.Frame,
                Recording = Recording,
            });
        }

        /// <summary>What ObjectEvents did, so the polls can tell hooked changes from bypassed ones.</summary>
        public void OnHook(AuditHook hook, Object target)
        {
            if (_session == null) return;

            if (hook == AuditHook.Spawned && target is GameObject clone)
            {
                OnSpawned(clone);
            }
            else if ((hook == AuditHook.Destroying || hook == AuditHook.DestroyScheduled) && target is GameObject go)
            {
                // The count only drops when Unity really destroys it: adjust then. Until then the object
                // is still in the scene (a hooked Destroy unregisters it at once), so it is covered.
                _gone.Add(new Gone { Go = go, T = go.transform, Root = go.transform.root, Count = go.transform.hierarchyCount });
                if (hook == AuditHook.Destroying) _covered.Add(go.transform);
            }
            else if (hook == AuditHook.ActiveChanged && target is GameObject changed)
            {
                if (_session.TryGetIdForTransform(changed.transform, out ushort id) && IsFilled(id, changed.transform))
                {
                    Info(id).Active = changed.activeSelf;
                }
            }
            else if (hook == AuditHook.ParentChanged && target is Transform moved)
            {
                OnReparented(moved);
            }
        }

        private bool IsFilled(ushort id, Transform t) => ReferenceEquals(Info(id).T, t);

        private void OnSpawned(GameObject clone)
        {
            Transform root = clone.transform;
            root.GetComponentsInChildren(true, _transformBuf);
            foreach (Transform t in _transformBuf)
            {
                if (_session.TryGetIdForTransform(t, out ushort id)) Fill(ref Info(id), t);
            }

            _transformBuf.Clear();

            if (root.parent != null)
            {
                Adjust(root.root, root.hierarchyCount);
                return;
            }

            SceneCache cache = CacheOf(clone.scene);
            if (cache != null && !cache.Index.ContainsKey(root)) AddRoot(cache, root, root.hierarchyCount);
        }

        private void OnReparented(Transform t)
        {
            if (!_session.TryGetIdForTransform(t, out ushort id) || !IsFilled(id, t)) return;
            ref TrackedInfo info = ref Info(id);

            Transform oldRoot = info.Root;
            Transform newRoot = t.root;
            if (!ReferenceEquals(oldRoot, newRoot))
            {
                int count = t.hierarchyCount;
                if (oldRoot != null && oldRoot != t) Adjust(oldRoot, -count);
                if (newRoot != t) Adjust(newRoot, count);
            }

            info.Parent = t.parent;
            info.Root = newRoot;
        }

        // ---- The poll -------------------------------------------------------------------------

        /// <summary>One audit pass: call once per rendered frame, after the capture tick.</summary>
        public void Poll()
        {
            if (_session == null) return;

            if (_firstScanPending)
            {
                _firstScanPending = false;
                _firstScan = true;
                EnsureProbe();
            }

            long t0 = Stopwatch.GetTimestamp();
            HierarchyPoll();
            _firstScan = false;
            long t1 = Stopwatch.GetTimestamp();
            ActivePoll();
            long t2 = Stopwatch.GetTimestamp();
            MovementPoll();
            long t3 = Stopwatch.GetTimestamp();

            _last = new PollCosts { HierarchyMs = Ms(t1 - t0), ActiveMs = Ms(t2 - t1), MovementMs = Ms(t3 - t2) };
            const double alpha = 0.1;
            _average = new PollCosts
            {
                HierarchyMs = _average.HierarchyMs + (_last.HierarchyMs - _average.HierarchyMs) * alpha,
                ActiveMs = _average.ActiveMs + (_last.ActiveMs - _average.ActiveMs) * alpha,
                MovementMs = _average.MovementMs + (_last.MovementMs - _average.MovementMs) * alpha,
            };
        }

        /// <summary>The hierarchy poll alone (for cost measurements).</summary>
        internal void PollHierarchyOnly() { if (_session != null) HierarchyPoll(); }

        internal void PollActiveOnly() { if (_session != null) ActivePoll(); }

        internal void PollMovementOnly() { if (_session != null) MovementPoll(); }

        private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        // ---- Hierarchy poll -------------------------------------------------------------------

        private void HierarchyPoll()
        {
            ProcessGone();
            RefreshScenes(report: true);

            Dictionary<ushort, Transform>.Enumerator e = _session.EnumerateTracked();
            while (e.MoveNext())
            {
                ushort id = e.Current.Key;
                Transform t = e.Current.Value;
                ref TrackedInfo info = ref Info(id);

                if (!ReferenceEquals(info.T, t))
                {
                    if (t != null) Fill(ref info, t);
                    else info.T = t;
                }

                if (t == null)
                {
                    // An empty spawn that got a RectTransform: the recorder rebinds its ID at the next tick.
                    if (!info.Dead && !_session.IsEmptyOwnerAlive(id)) OnTrackedDead(id, ref info);
                    continue;
                }

                Transform parent = t.parent;
                if (!ReferenceEquals(parent, info.Parent)) OnParentBypassed(id, ref info, t, parent);
            }
        }

        // Hooked destroys lower their root's count when Unity really destroys them.
        private void ProcessGone()
        {
            for (int i = _gone.Count - 1; i >= 0; i--)
            {
                Gone g = _gone[i];
                if (g.Go != null) continue;

                _covered.Remove(g.T);
                if (g.Root != null) Adjust(g.Root, -g.Count);
                _gone[i] = _gone[_gone.Count - 1];
                _gone.RemoveAt(_gone.Count - 1);
            }
        }

        private void Adjust(Transform root, int delta)
        {
            SceneCache cache = CacheOf(root.gameObject.scene);
            if (cache != null && cache.Index.TryGetValue(root, out int index)) cache.Counts[index] += delta;
        }

        private SceneCache CacheOf(Scene scene)
        {
            foreach (SceneCache c in _caches) if (c.Scene.handle == scene.handle) return c;
            return null;
        }

        private void RefreshScenes(bool report)
        {
            _stamp++;
            Scene recorded = _recordedScene;

            for (int i = 0; i < SceneManager.sceneCount; i++) Touch(SceneManager.GetSceneAt(i), report);
            if (_ddol.IsValid()) Touch(_ddol, report);

            for (int i = _caches.Count - 1; i >= 0; i--)
            {
                if (_caches[i].Stamp != _stamp) _caches.RemoveAt(i);
            }

            foreach (SceneCache c in _caches)
            {
                c.Recorded = c.Scene.handle == recorded.handle;
                c.Ddol = c.Scene.handle == _ddol.handle;
                PollRoots(c, report);
            }
        }

        private void Touch(Scene scene, bool report)
        {
            if (!scene.IsValid() || !scene.isLoaded && scene.handle != _ddol.handle) return;

            SceneCache cache = CacheOf(scene);
            if (cache == null)
            {
                cache = new SceneCache { Scene = scene };
                _caches.Add(cache);
                cache.Recorded = scene.handle == _recordedScene.handle;
                cache.Ddol = scene.handle == _ddol.handle;
                Refetch(cache, report);
            }

            cache.Stamp = _stamp;
        }

        private void PollRoots(SceneCache c, bool report)
        {
            _removeIdx.Clear();
            List<Transform> roots = c.Roots;
            List<int> counts = c.Counts;
            for (int i = 0; i < roots.Count; i++)
            {
                Transform root = roots[i];
                if (root == null)
                {
                    _removeIdx.Add(i);
                    continue;
                }

                int count = root.hierarchyCount;
                if (count == counts[i]) continue;

                counts[i] = count;
                ScanRoot(root, c, report);
            }

            // A tracked object that vanished may have been replaced by an unhooked creation under
            // the same root in the same frame: the count did not move, so look again.
            for (int i = _removeIdx.Count - 1; i >= 0; i--) RemoveRootAt(c, _removeIdx[i]);

            if (c.Scene.rootCount != c.RootCountSeen) Refetch(c, report);
        }

        private static void RemoveRootAt(SceneCache c, int index)
        {
            Transform removed = c.Roots[index];
            int last = c.Roots.Count - 1;
            if (index != last)
            {
                c.Roots[index] = c.Roots[last];
                c.Counts[index] = c.Counts[last];
                c.Index[c.Roots[index]] = index;
            }

            c.Roots.RemoveAt(last);
            c.Counts.RemoveAt(last);
            c.Index.Remove(removed);
            c.RootCountSeen--;
        }

        private static void AddRoot(SceneCache c, Transform root, int count)
        {
            c.Index[root] = c.Roots.Count;
            c.Roots.Add(root);
            c.Counts.Add(count);
            c.RootCountSeen++;
        }

        // Reads the scene's roots again: first sight of a scene, or the root count no longer matches.
        private void Refetch(SceneCache c, bool report)
        {
            c.Scene.GetRootGameObjects(_rootBuf);

            _tmpRoots.Clear();
            _tmpCounts.Clear();
            var added = 0;
            foreach (GameObject go in _rootBuf)
            {
                Transform root = go.transform;
                if (c.Index.TryGetValue(root, out int old))
                {
                    _tmpRoots.Add(root);
                    _tmpCounts.Add(c.Counts[old]);
                }
                else
                {
                    _tmpRoots.Add(root);
                    _tmpCounts.Add(-1); // scanned below
                    added++;
                }
            }

            c.Roots.Clear();
            c.Counts.Clear();
            c.Index.Clear();
            for (int i = 0; i < _tmpRoots.Count; i++) AddRoot(c, _tmpRoots[i], _tmpCounts[i]);
            c.RootCountSeen = c.Scene.rootCount;
            _rootBuf.Clear();

            if (added == 0) return;
            for (int i = 0; i < c.Roots.Count; i++)
            {
                if (c.Counts[i] != -1) continue;
                Transform root = c.Roots[i];
                c.Counts[i] = root.hierarchyCount;
                ScanRoot(root, c, report);
            }
        }

        // Walks one root's subtree. An untracked object whose parent is tracked (or that is a root)
        // is the top of one cause: it is reported once, and its descendants are not looked at as causes.
        private void ScanRoot(Transform root, SceneCache c, bool report)
        {
            _stack.Push((root, false));
            while (_stack.Count > 0)
            {
                (Transform t, bool parentUntracked) = _stack.Pop();
                if (SceneWalk.IsSkipped(t)) continue; // never tracked by design, nor its subtree

                bool tracked = _session.TryGetIdForTransform(t, out ushort id);
                if (tracked)
                {
                    if (!ReferenceEquals(Info(id).T, t)) Fill(ref Info(id), t);
                }
                else if (!parentUntracked)
                {
                    OnUntrackedTop(t, c, report);
                }

                for (int i = 0; i < t.childCount; i++) _stack.Push((t.GetChild(i), !tracked));
            }
        }

        private void OnUntrackedTop(Transform t, SceneCache c, bool report)
        {
            if (!_known.Add(t) || !report) return;
            if (_firstScan && !c.Recorded) return; // other scenes were there before the recorder: baseline
            for (Transform p = t; p != null; p = p.parent)
            {
                if (_covered.Contains(p)) return;
            }

            bool hasRenderer = t.GetComponentInChildren<Renderer>(true) != null;
            string name = t.name;

            if (c.Recorded)
            {
                string how = "It was not created through the hooks (a raw Instantiate or new GameObject from an assembly the hooks do not reach, an Inspector UnityEvent, a package), so the recording does not know it exists. " +
                             "It is picked up, as an empty object, only if something tracked is put under it.";
                _sink(new Finding
                {
                    Category = ProfilerCategory.Created,
                    Severity = hasRenderer ? AuditSeverity.Error : AuditSeverity.Warning,
                    Key = $"created:untracked:{name}",
                    Title = ProfilerAdvice.TitleFor(ProfilerCategory.Created, "created:untracked:"),
                    Message = $"'{name}' appeared in the recorded scene. {how} " +
                              (hasRenderer ? "It renders, so the replay will be missing something visible." : "It has no renderer, so only its effects are missing from the replay.") +
                              (Recording ? string.Empty : " Nothing is recording right now; a recording started later cannot describe it either."),
                    ObjectPath = PathOf(t),
                    Target = t.gameObject,
                    Frame = Time.frameCount,
                    Recording = Recording,
                });
                return;
            }

            string sceneName = c.Ddol ? DdolSceneName : c.Scene.name;
            _sink(new Finding
            {
                Category = ProfilerCategory.Created,
                Severity = AuditSeverity.Info,
                Key = $"created:extra:{sceneName}",
                Title = ProfilerAdvice.TitleFor(ProfilerCategory.Created, "created:extra:"),
                Message = $"'{name}' is in {(c.Ddol ? "DontDestroyOnLoad" : $"the additive scene '{sceneName}'")}, which is not recorded by design: only the scene that holds the recorder is. " +
                          "Further untracked objects there are counted in this row.",
                ObjectPath = PathOf(t),
                Target = t.gameObject,
                Frame = Time.frameCount,
                Recording = Recording,
            });

            if (hasRenderer && _watched.Count < MaxWatched)
            {
                _watched.Add(new Watched { T = t, Pos = t.position, Rot = t.rotation });
            }
        }

        // A tracked transform is gone: destroyed with the hooks bypassed, or replaced.
        private void OnTrackedDead(ushort id, ref TrackedInfo info)
        {
            info.Dead = true;
            if (_session.IsExpectedDeath(id)) return; // a delayed Destroy: the sweep reports it as expected

            ReportGone(id, ref info);
        }

        private void ReportGone(ushort id, ref TrackedInfo info)
        {
            // Another unhooked creation may have taken the dead one's place under its root: look again.
            if (info.Root != null) MarkDirty(info.Root);

            string name = info.Name ?? "?";
            GameObject survivor = info.Go;
            bool recording = Recording;

            if (survivor != null)
            {
                _sink(new Finding
                {
                    Category = ProfilerCategory.Replaced,
                    Severity = AuditSeverity.Error,
                    Key = $"replaced:{id}",
                    Title = ProfilerAdvice.TitleFor(ProfilerCategory.Replaced, "replaced:"),
                    Message = $"The Transform of '{name}' (ObjectID {id}) was replaced, usually by a RectTransform when a UI component was added. The GameObject lives but the recorder lost its Transform, " +
                              "so the replay deletes the object and everything under it. It stays deleted: it has no ObjectID any more. " +
                              "(Objects made with new GameObject survive this: only scene objects and prefab clones are affected.)" +
                              (recording ? string.Empty : " Nothing is recording right now; the next recording will not show it either."),
                    ObjectPath = PathOf(survivor.transform),
                    Target = survivor,
                    ObjectId = id,
                    Frame = Time.frameCount,
                    Recording = recording,
                });
                return;
            }

            _sink(new Finding
            {
                Category = ProfilerCategory.Destroyed,
                Severity = AuditSeverity.Warning,
                Key = $"destroyed:poll:{id}",
                Title = ProfilerAdvice.TitleFor(ProfilerCategory.Destroyed, "destroyed:poll"),
                Message = $"'{name}' (ObjectID {id}) was destroyed without the recorder being told (a Destroy that bypassed the hooks). " +
                          (recording
                              ? "DeleteObject is emitted when the capture tick notices, which can be a frame late; it is corrected in the replay."
                              : "Nothing is recording; the start snapshot of the next recording deletes it."),
                ObjectPath = name,
                ObjectId = id,
                Frame = Time.frameCount,
                Recording = recording,
            });
        }

        // Makes the root's next gate comparison fail, so it is walked again.
        private void MarkDirty(Transform root)
        {
            Adjust(root, int.MinValue / 2);
        }

        private void OnParentBypassed(ushort id, ref TrackedInfo info, Transform t, Transform parent)
        {
            Transform oldParent = info.Parent;
            string from = oldParent != null ? oldParent.name : "the scene root (or a destroyed parent)";
            string to = parent != null ? parent.name : "the scene root";
            bool untracked = parent != null && !_session.TryGetIdForTransform(parent, out _);
            bool recording = Recording;

            info.Parent = parent;
            info.Root = t.root;

            // Reparented across roots: the roots' counts changed without a hook, so they are walked
            // and any new unrelated object is found too; nothing else to adjust.
            _sink(new Finding
            {
                Category = ProfilerCategory.Parent,
                Severity = recording ? AuditSeverity.Error : AuditSeverity.Warning,
                Key = $"parent:poll:{id}",
                Title = ProfilerAdvice.TitleFor(ProfilerCategory.Parent, "parent:poll"),
                Message = $"'{t.name}' (ObjectID {id}) was moved from '{from}' to '{to}' without the hooks. " +
                          (recording
                              ? "The replay keeps the old parent, so its position is relative to the wrong object until a new recording starts."
                              : "Nothing is recording; the start snapshot of the next recording describes the new parent.") +
                          (untracked ? " The new parent is not tracked, so the replay places it at the scene root." : string.Empty),
                ObjectPath = PathOf(t),
                Target = t.gameObject,
                ObjectId = id,
                Frame = Time.frameCount,
                Recording = recording,
            });
        }

        // ---- Active poll ----------------------------------------------------------------------

        private void ActivePoll()
        {
            Dictionary<ushort, Transform>.Enumerator e = _session.EnumerateTracked();
            while (e.MoveNext())
            {
                Transform t = e.Current.Value;
                if (t == null) continue;

                ref TrackedInfo info = ref Info(e.Current.Key);
                if (!ReferenceEquals(info.T, t)) continue; // first seen by the hierarchy poll

                bool active = info.Go.activeSelf;
                if (active == info.Active) continue;

                info.Active = active;
                bool recording = Recording;
                ushort id = e.Current.Key;
                _sink(new Finding
                {
                    Category = ProfilerCategory.Active,
                    Severity = recording ? AuditSeverity.Error : AuditSeverity.Warning,
                    Key = $"active:poll:{id}",
                    Title = ProfilerAdvice.TitleFor(ProfilerCategory.Active, "active:poll"),
                    Message = $"'{info.Name}' (ObjectID {id}) was {(active ? "activated" : "deactivated")} without the hooks (SetActive from an unhooked assembly, an Inspector UnityEvent, an Animation or Timeline track). " +
                              (recording
                                  ? "The replay still shows it " + (active ? "hidden" : "visible") + "."
                                  : "Nothing is recording; the start snapshot of the next recording carries the real state."),
                    ObjectPath = PathOf(t),
                    Target = info.Go,
                    ObjectId = id,
                    Frame = Time.frameCount,
                    Recording = recording,
                });
            }
        }

        // ---- Movement poll --------------------------------------------------------------------

        private void MovementPoll()
        {
            int tick = _session.CaptureTickCount;
            if (tick == _lastJudgedTick) return; // only judge right after a capture tick
            _lastJudgedTick = tick;

            // The tick only moves baselines when it sampled (a streamer is attached): without one
            // there is no baseline to compare against.
            bool sampled = _session.LastSampledTick == tick && _session.Streamer != null;
            DeltaChangeGate gate = Serializer.ChangeGate;

            Dictionary<ushort, Transform>.Enumerator e = _session.EnumerateTracked();
            while (e.MoveNext())
            {
                Transform t = e.Current.Value;
                if (t == null) continue;

                ushort id = e.Current.Key;
                ref TrackedInfo info = ref Info(id);
                if (!ReferenceEquals(info.T, t)) continue;

                Vector3 pos = t.localPosition;
                Quaternion rot = t.localRotation;
                Vector3 scale = t.localScale;

                bool outOfRange = !Serializer.FitsTruePosition(pos) || !Serializer.FitsTrueScale(scale);
                if (outOfRange && !info.OutOfRange) ReportOutOfRange(id, t, pos, scale);
                info.OutOfRange = outOfRange;

                if (sampled && !outOfRange && _session.TryGetLastSent(id, out TrackedState sent))
                {
                    bool off = gate.PositionChanged(pos, sent.LastSentPosition) ||
                               gate.RotationChanged(rot, sent.LastSentRotation) ||
                               gate.ScaleChanged(scale, sent.LastSentScale);
                    if (!off)
                    {
                        info.Strikes = 0;
                        info.DriftReported = false;
                    }
                    else
                    {
                        // A moving object lags its baseline by design; only one that sits still and
                        // is still off its baseline after several ticks has drifted.
                        bool atRest = !gate.PositionChanged(pos, info.Pos) &&
                                      !gate.RotationChanged(rot, info.Rot) &&
                                      !gate.ScaleChanged(scale, info.Scale);
                        if (!atRest) info.Strikes = 0;
                        else if (info.Strikes < byte.MaxValue) info.Strikes++;

                        if (info.Strikes >= DriftTicks && !info.DriftReported)
                        {
                            info.DriftReported = true;
                            ReportDrift(id, t, pos, sent.LastSentPosition);
                        }
                    }
                }

                info.Pos = pos;
                info.Rot = rot;
                info.Scale = scale;
            }

            PollWatched();
        }

        private void ReportOutOfRange(ushort id, Transform t, Vector3 pos, Vector3 scale)
        {
            _sink(new Finding
            {
                Category = ProfilerCategory.Movement,
                Severity = AuditSeverity.Error,
                Key = $"move:range:{id}",
                Title = ProfilerAdvice.TitleFor(ProfilerCategory.Movement, "move:range"),
                Message = $"'{t.name}' (ObjectID {id}) has local position {pos} and scale {scale}, outside the configured absolute range. " +
                          "The recorder clamps it, so its replayed transform is wrong while it stays there.",
                ObjectPath = PathOf(t),
                Target = t.gameObject,
                ObjectId = id,
                Frame = Time.frameCount,
                Recording = Recording,
            });
        }

        private void ReportDrift(ushort id, Transform t, Vector3 pos, Vector3 baseline)
        {
            _sink(new Finding
            {
                Category = ProfilerCategory.Movement,
                Severity = AuditSeverity.Error,
                Key = $"move:drift:{id}",
                Title = ProfilerAdvice.TitleFor(ProfilerCategory.Movement, "move:drift"),
                Message = $"'{t.name}' (ObjectID {id}) has been off the recorder's baseline for {DriftTicks} capture ticks while standing still (real local position {pos}, baseline {baseline}). " +
                          "The replay shows it somewhere else.",
                ObjectPath = PathOf(t),
                Target = t.gameObject,
                ObjectId = id,
                Frame = Time.frameCount,
                Recording = Recording,
            });
        }

        private void PollWatched()
        {
            for (int i = _watched.Count - 1; i >= 0; i--)
            {
                Watched w = _watched[i];
                if (w.T == null)
                {
                    _watched.RemoveAt(i);
                    continue;
                }

                if (w.Reported) continue;
                Vector3 pos = w.T.position;
                if ((pos - w.Pos).sqrMagnitude < 1e-6f && Quaternion.Angle(w.T.rotation, w.Rot) < 0.01f) continue;

                w.Reported = true;
                _watched[i] = w;
                _sink(new Finding
                {
                    Category = ProfilerCategory.Movement,
                    Severity = AuditSeverity.Warning,
                    Key = $"move:untracked:{w.T.name}",
                    Title = ProfilerAdvice.TitleFor(ProfilerCategory.Movement, "move:untracked"),
                    Message = $"'{w.T.name}' renders and is moving, but it is not in the recorded scene, so the replay never shows it.",
                    ObjectPath = PathOf(w.T),
                    Target = w.T.gameObject,
                    Frame = Time.frameCount,
                    Recording = Recording,
                });
            }
        }

        // ---- Helpers --------------------------------------------------------------------------

        private static ProfilerCategory Map(AuditCategory category) => category switch
        {
            AuditCategory.Created => ProfilerCategory.Created,
            AuditCategory.Destroyed => ProfilerCategory.Destroyed,
            AuditCategory.Active => ProfilerCategory.Active,
            AuditCategory.Parent => ProfilerCategory.Parent,
            _ => ProfilerCategory.Tracking,
        };

        private static Transform TransformOf(Object target) => target switch
        {
            GameObject go => go.transform,
            Component c => c.transform,
            _ => null,
        };

        internal static string PathOf(Transform t)
        {
            if (t == null) return string.Empty;
            string path = t.name;
            for (Transform p = t.parent; p != null; p = p.parent) path = p.name + "/" + path;
            return path;
        }
    }
}
