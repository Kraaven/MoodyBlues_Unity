using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using MoodyBlues.EditorTools.RuntimeProfiler;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.PlayMode
{
    /// <summary>
    /// The runtime profiler's auditor against a real session manager. Each test drives the auditor
    /// itself (one Poll per step, right after a capture tick, like the player-loop step does) and
    /// reads what it reported.
    /// </summary>
    [TestFixture]
    public sealed class RuntimeProfilerTests : SessionFixture
    {
        private readonly List<Finding> _found = new();
        private RuntimeAuditor _auditor;
        private readonly List<GameObject> _strays = new();
        private Scene _extraScene;

        [UnitySetUp]
        public IEnumerator ProfilerSetUp()
        {
            // The real profiler (on by default) must not run beside the auditor under test.
            RuntimeProfiler.OverrideAuditingForTests(false);
            RuntimeProfiler.Log.Clear();
            _found.Clear();
            yield return null;
        }

        [UnityTearDown]
        public IEnumerator ProfilerTearDown()
        {
            MoodyBluesAudit.Enabled = false;
            if (_auditor != null)
            {
                MoodyBluesAudit.Reported -= _auditor.OnAuditEntry;
                MoodyBluesAudit.Hooked -= _auditor.OnHook;
                _auditor.Unbind();
                _auditor = null;
            }

            foreach (GameObject go in _strays) if (go != null) Object.Destroy(go);
            _strays.Clear();
            if (_extraScene.IsValid() && _extraScene.isLoaded) yield return SceneManager.UnloadSceneAsync(_extraScene);
            RuntimeProfiler.OverrideAuditingForTests(null);
            RuntimeProfiler.Log.Clear();
        }

        // ---- Helpers --------------------------------------------------------------------------

        /// <summary>Builds Root > {Victim, Other > Kid, Src > SrcKid}, a manager with Src in the library, and an auditor bound to it.</summary>
        private IEnumerator Boot(bool recording = true, bool bindAuditor = true)
        {
            GameObject root = Inactive("Root");
            Child("Victim", root.transform);
            GameObject other = Child("Other", root.transform);
            Child("Kid", other.transform);
            GameObject source = Child("Src", root.transform);
            Child("SrcKid", source.transform);
            AddRuntimeManager(root.transform, source);
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;
            if (recording) Manager.AttachStreamerForTests(Streamer);
            if (bindAuditor) AttachAuditor();
        }

        private void AttachAuditor()
        {
            _auditor = new RuntimeAuditor(f => _found.Add(f));
            MoodyBluesAudit.Enabled = true;
            MoodyBluesAudit.Reported += _auditor.OnAuditEntry;
            MoodyBluesAudit.Hooked += _auditor.OnHook;
            _auditor.Bind(Manager);
            _found.Clear();
        }

        private GameObject Find(string name)
        {
            foreach (GameObject root in TestScene.GetRootGameObjects())
            {
                Transform t = root.name == name ? root.transform : root.transform.Find(name) ?? FindDeep(root.transform, name);
                if (t != null) return t.gameObject;
            }
            return null;
        }

        private static Transform FindDeep(Transform t, string name)
        {
            foreach (Transform c in t)
            {
                if (c.name == name) return c;
                Transform d = FindDeep(c, name);
                if (d != null) return d;
            }
            return null;
        }

        /// <summary>One frame step as the player loop does it: capture tick, then the audit.</summary>
        private void TickAndPoll()
        {
            Manager.CaptureTickForTests();
            _auditor.Poll();
        }

        private IEnumerator Frames(int n)
        {
            for (int i = 0; i < n; i++)
            {
                yield return null;
                TickAndPoll();
            }
        }

        private GameObject Spawn(GameObject prefab, Transform parent = null)
        {
            GameObject clone = null;
            ObjectEvents.BeginSpawn();
            try { clone = parent != null ? Object.Instantiate(prefab, parent) : Object.Instantiate(prefab); }
            finally { ObjectEvents.EndSpawn(prefab, clone); }
            Op("spawn", clone);
            return clone;
        }

        private readonly System.Text.StringBuilder _ops = new();

        private void Op(string what, GameObject go) =>
            _ops.AppendLine($"f{Time.frameCount} {what} {(go != null ? go.name + "#" + go.GetHashCode() + " parent=" + (go.transform.parent != null ? go.transform.parent.name + "#" + go.transform.parent.gameObject.GetHashCode() : "-") : "null")}");

        private void HookedDestroy(GameObject go)
        {
            Op("destroy", go);
            ObjectEvents.Destroying(go);
            Object.Destroy(go);
        }

        private void HookedSetActive(GameObject go, bool active)
        {
            go.SetActive(active);
            ObjectEvents.ActiveChanged(go);
        }

        private void HookedSetParent(Transform t, Transform parent)
        {
            Op("setparent->" + (parent != null ? parent.name + "#" + parent.gameObject.GetHashCode() : "null"), t.gameObject);
            t.SetParent(parent, true);
            ObjectEvents.ParentChanged(t);
        }

        private List<Finding> Of(ProfilerCategory category) => _found.FindAll(f => f.Category == category);

        private static void BreakBaseline(MoodyBluesSessionManager manager, ushort id, Vector3 offset)
        {
            Assert.IsTrue(manager.TryGetLastSent(id, out TrackedState state));
            state.LastSentPosition += offset;
            typeof(MoodyBluesSessionManager)
                .GetMethod("SetBaseline", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(manager, new object[] { id, state });
        }

        // ---- Creation -------------------------------------------------------------------------

        [UnityTest]
        public IEnumerator RawCreate_IsReportedOnce_AndItsChildrenAreNot()
        {
            yield return Boot();

            var raw = new GameObject("RawThing");
            Child("RawKid", raw.transform);
            var visible = new GameObject("RawVisible");
            visible.AddComponent<MeshRenderer>();

            yield return Frames(6);

            List<Finding> created = Of(ProfilerCategory.Created);
            Assert.AreEqual(2, created.Count, string.Join("\n", created.Select(f => f.Key + " " + f.Message)));
            Finding plain = created.Find(f => f.ObjectPath.EndsWith("RawThing"));
            Finding rendered = created.Find(f => f.ObjectPath.EndsWith("RawVisible"));
            Assert.AreEqual(AuditSeverity.Warning, plain.Severity, "no renderer: only its effects are missing");
            Assert.AreEqual(AuditSeverity.Error, rendered.Severity, "a visible object missing from the replay is wrong data");
            Assert.AreEqual(2, _found.Count, "nothing else");

            Object.Destroy(raw);
            Object.Destroy(visible);
        }

        [UnityTest]
        public IEnumerator UnlistedPrefab_IsReportedExactlyOnce_AsAnError_AndGroupsInTheLog()
        {
            yield return Boot();
            var ball = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Samples/Prefabs/Ball.prefab");
            Assert.IsNotNull(ball);

            GameObject clone = Spawn(ball);
            yield return Frames(6);

            List<Finding> created = Of(ProfilerCategory.Created);
            Assert.AreEqual(1, created.Count, "the audit entry is the only report: neither the creation poll nor the children repeat it\n" +
                                              string.Join("\n", _found.Select(f => f.Key + " " + f.Message)));
            Assert.AreEqual(AuditSeverity.Error, created[0].Severity);
            StringAssert.StartsWith("created:prefab:", created[0].Key);
            Assert.AreEqual(1, _found.Count);

            Spawn(ball);
            Spawn(ball);
            yield return Frames(3);

            var log = new ProfilerLog();
            foreach (Finding f in _found) log.Add(f, DateTime.UtcNow.Ticks);
            Assert.AreEqual(1, log.Entries.Count, "three spawns of one prefab are one row");
            Assert.AreEqual(3, log.Entries[0].Count);
            Assert.AreEqual(1, log.CountOf(AuditSeverity.Error));

            Object.Destroy(clone);
        }

        [UnityTest]
        public IEnumerator ListedPrefab_ThroughTheHooks_ReportsNothing_EvenWithNestedAndChildSpawns()
        {
            yield return Boot();
            GameObject source = Find("Src");

            GameObject a = Spawn(source);
            GameObject b = Spawn(source, Find("Other").transform);
            yield return Frames(6);

            Assert.IsTrue(Manager.TryGetIdForTransform(a.transform, out _));
            Assert.IsTrue(Manager.TryGetIdForTransform(b.transform, out _));
            Assert.AreEqual(0, _found.Count, string.Join("\n", _found.Select(f => f.Key + " " + f.Message)));
        }

        [UnityTest]
        public IEnumerator CreatedUnsupported_FromTheHooks_IsNotReportedAgainByThePoll()
        {
            yield return Boot();

            var go = new GameObject("Built");
            ObjectEvents.CreatedUnsupported(go, "new GameObject");
            yield return Frames(4);

            Assert.AreEqual(1, Of(ProfilerCategory.Created).Count, string.Join("\n", _found.Select(f => f.Key)));
            Object.Destroy(go);
        }

        [UnityTest]
        public IEnumerator UntrackedObjectsInDontDestroyOnLoad_AndAdditiveScenes_AreInfoOnly()
        {
            yield return Boot();

            var ddol = new GameObject("DdolRaw");
            var ddol2 = new GameObject("DdolRaw2");
            Object.DontDestroyOnLoad(ddol);
            Object.DontDestroyOnLoad(ddol2);
            _strays.Add(ddol);
            _strays.Add(ddol2);

            _extraScene = SceneManager.CreateScene("MBExtra_" + Guid.NewGuid().ToString("N").Substring(0, 6));
            var inExtra = new GameObject("ExtraRaw");
            SceneManager.MoveGameObjectToScene(inExtra, _extraScene);

            yield return Frames(6);

            List<Finding> created = Of(ProfilerCategory.Created);
            Assert.IsTrue(created.All(f => f.Severity == AuditSeverity.Info), string.Join("\n", created.Select(f => f.Severity + " " + f.Key)));
            Assert.IsTrue(created.Exists(f => f.Key == "created:extra:DontDestroyOnLoad"));
            Assert.IsTrue(created.Exists(f => f.Key.StartsWith("created:extra:MBExtra_")));

            int count = _found.Count;
            yield return Frames(10);
            Assert.AreEqual(count, _found.Count, "reported once, not every frame");
        }

        [UnityTest]
        public IEnumerator UntrackedRendererInAnotherScene_ThatMoves_IsReportedOnce()
        {
            yield return Boot();

            var thing = new GameObject("Roamer");
            thing.AddComponent<MeshRenderer>();
            Object.DontDestroyOnLoad(thing);
            _strays.Add(thing);
            yield return Frames(3);
            Assert.AreEqual(0, Of(ProfilerCategory.Movement).Count);

            for (int i = 0; i < 5; i++)
            {
                thing.transform.position += Vector3.right;
                yield return Frames(1);
            }

            List<Finding> moved = Of(ProfilerCategory.Movement);
            Assert.AreEqual(1, moved.Count);
            Assert.AreEqual(AuditSeverity.Warning, moved[0].Severity);
        }

        // ---- Destruction ----------------------------------------------------------------------

        [UnityTest]
        public IEnumerator RawDestroy_IsReportedOnce_AsAWarning()
        {
            yield return Boot();
            GameObject victim = Find("Victim");
            Manager.TryGetIdForTransform(victim.transform, out ushort id);

            Object.Destroy(victim);
            yield return Frames(6);

            List<Finding> gone = Of(ProfilerCategory.Destroyed);
            Assert.AreEqual(1, gone.Count, string.Join("\n", _found.Select(f => f.Category + " " + f.Key + " " + f.Message)));
            Assert.AreEqual(AuditSeverity.Warning, gone[0].Severity, "corrected when the capture tick notices");
            Assert.AreEqual(id, gone[0].ObjectId);
            StringAssert.Contains("Victim", gone[0].Message);
            Assert.AreEqual(1, _found.Count);
        }

        [UnityTest]
        public IEnumerator RawDestroy_WhileNothingRecords_SaysSo()
        {
            yield return Boot(recording: false);

            Object.Destroy(Find("Victim"));
            yield return Frames(4);

            Finding f = Of(ProfilerCategory.Destroyed).Single();
            Assert.IsFalse(f.Recording);
            StringAssert.Contains("Nothing is recording", f.Message);
        }

        [UnityTest]
        public IEnumerator HookedAndScheduledDestroys_ReportNothing()
        {
            yield return Boot();
            GameObject hooked = Find("Victim");
            GameObject scheduled = Find("Kid");

            HookedDestroy(hooked);
            ObjectEvents.DestroyScheduled(scheduled);
            Object.Destroy(scheduled, 0.05f);
            yield return new WaitForSeconds(0.25f);
            TickAndPoll();
            yield return Frames(3);

            Assert.IsTrue(_found.All(f => f.Severity == AuditSeverity.Info),
                string.Join("\n", _found.Select(f => f.Severity + " " + f.Key + " " + f.Message)));
        }

        [UnityTest]
        public IEnumerator TransformReplacedByRectTransform_IsNotReportedAsDestroyed()
        {
            yield return Boot();
            GameObject target = Find("Other");
            GameObject kid = Find("Kid");
            Manager.TryGetIdForTransform(target.transform, out ushort id);

            target.AddComponent<RectTransform>(); // what adding a UI component does
            yield return Frames(6);

            Assert.IsTrue(target != null, "the GameObject lives");
            Assert.AreEqual(0, Of(ProfilerCategory.Destroyed).Count, string.Join("\n", _found.Select(f => f.Key + " " + f.Message)));
            List<Finding> replaced = Of(ProfilerCategory.Replaced);
            Assert.AreEqual(1, replaced.Count);
            Assert.AreEqual(AuditSeverity.Error, replaced[0].Severity);
            Assert.AreEqual(id, replaced[0].ObjectId);
            Assert.IsTrue(kid != null);
        }

        [UnityTest]
        public IEnumerator TrackedObjectMovedToDontDestroyOnLoad_StaysAudited()
        {
            // Roots that exist before the manager's Awake are tracked.
            var persist = new GameObject("Persist");
            _strays.Add(persist);
            yield return Boot();
            Assert.IsTrue(Manager.TryGetIdForTransform(persist.transform, out _));

            Object.DontDestroyOnLoad(persist);
            yield return Frames(6);
            Assert.AreEqual(0, _found.Count, "moving a tracked root to DontDestroyOnLoad is not a problem");

            persist.SetActive(false); // bypassed: still seen there
            yield return Frames(3);
            Assert.AreEqual(1, Of(ProfilerCategory.Active).Count);
        }

        // ---- Active state and parent ----------------------------------------------------------

        [UnityTest]
        public IEnumerator RawSetActive_IsReported_HookedIsNot()
        {
            yield return Boot();
            GameObject a = Find("Victim");
            GameObject b = Find("Kid");

            HookedSetActive(b, false);
            yield return Frames(4);
            Assert.AreEqual(0, _found.Count, "a hooked SetActive is fine");

            a.SetActive(false);
            yield return Frames(4);

            List<Finding> active = Of(ProfilerCategory.Active);
            Assert.AreEqual(1, active.Count);
            Assert.AreEqual(AuditSeverity.Error, active[0].Severity, "while recording the replay shows it visible");
            Assert.AreEqual(1, _found.Count);

            yield return Frames(10);
            Assert.AreEqual(1, _found.Count, "one change, one report");

            a.SetActive(true);
            yield return Frames(4);
            var log = new ProfilerLog();
            foreach (Finding f in _found) log.Add(f, 1);
            Assert.AreEqual(1, log.Entries.Count, "toggling the same object again joins its row");
            Assert.AreEqual(2, log.Entries[0].Count);
        }

        [UnityTest]
        public IEnumerator RawSetActive_WhileNothingRecords_IsAWarning()
        {
            yield return Boot(recording: false);
            Find("Victim").SetActive(false);
            yield return Frames(4);

            Finding f = Of(ProfilerCategory.Active).Single();
            Assert.AreEqual(AuditSeverity.Warning, f.Severity, "the next recording's start snapshot carries the real state");
            StringAssert.Contains("Nothing is recording", f.Message);
        }

        [UnityTest]
        public IEnumerator RawSetParent_IsReported_HookedIsNot()
        {
            yield return Boot();
            Transform kid = Find("Kid").transform;
            Transform victim = Find("Victim").transform;
            Transform other = Find("Other").transform;

            HookedSetParent(kid, victim);
            yield return Frames(4);
            Assert.AreEqual(0, _found.Count, "a hooked SetParent is fine");

            kid.SetParent(other, true);
            yield return Frames(4);

            List<Finding> parent = Of(ProfilerCategory.Parent);
            Assert.AreEqual(1, parent.Count);
            Assert.AreEqual(AuditSeverity.Error, parent[0].Severity);
            Assert.AreEqual(1, _found.Count);
        }

        [UnityTest]
        public IEnumerator ChangesBeforeAuditingStarted_AreTheBaseline()
        {
            yield return Boot(bindAuditor: false);

            Find("Victim").SetActive(false);
            Find("Kid").transform.SetParent(Find("Victim").transform);
            var raw = new GameObject("EarlyRaw");
            Object.Destroy(Find("Src"));
            yield return null;

            AttachAuditor();
            yield return Frames(8);
            Assert.AreEqual(0, _found.Count, string.Join("\n", _found.Select(f => f.Category + " " + f.Key)));

            Find("Victim").SetActive(true);
            yield return Frames(3);
            Assert.AreEqual(1, Of(ProfilerCategory.Active).Count, "changes after the baseline are reported");
            Object.Destroy(raw);
        }

        // ---- Movement -------------------------------------------------------------------------

        [UnityTest]
        public IEnumerator ABaselineThatStaysBroken_IsReportedAsDriftOnce()
        {
            yield return Boot();
            Transform victim = Find("Victim").transform;
            Manager.TryGetIdForTransform(victim, out ushort id);
            Manager.CaptureTickForTests();
            _auditor.Poll();

            for (int i = 0; i < RuntimeAuditor.DriftTicks - 1; i++)
            {
                Manager.CaptureTickForTests();
                BreakBaseline(Manager, id, new Vector3(5f, 0f, 0f)); // as if the tick had not repaired it
                _auditor.Poll();
            }

            Assert.AreEqual(0, Of(ProfilerCategory.Movement).Count, "persistence is required");

            Manager.CaptureTickForTests();
            BreakBaseline(Manager, id, new Vector3(5f, 0f, 0f));
            _auditor.Poll();

            for (int i = 0; i < 4; i++)
            {
                Manager.CaptureTickForTests();
                BreakBaseline(Manager, id, new Vector3(5f, 0f, 0f));
                _auditor.Poll();
            }

            List<Finding> drift = Of(ProfilerCategory.Movement);
            Assert.AreEqual(1, drift.Count);
            StringAssert.StartsWith("move:drift:", drift[0].Key);
            Assert.AreEqual(AuditSeverity.Error, drift[0].Severity);
        }

        [UnityTest]
        public IEnumerator AMovingObject_IsNeverDrift_EvenWhenALateScriptMovesItAfterTheTick()
        {
            yield return Boot();
            Transform mover = Find("Victim").transform;

            var late = mover.gameObject.AddComponent<TestLastLateUpdate>();
            int step = 0;
            late.Callback = () => mover.position = new Vector3(step++ * 0.37f, 0f, 0f); // order 32000: after the capture tick

            yield return Frames(60);
            Assert.AreEqual(0, _found.Count, string.Join("\n", _found.Select(f => f.Category + " " + f.Key + " " + f.Message)));
        }

        [UnityTest]
        public IEnumerator ValuesOutsideTheRecordedRange_AreReportedOnce_UntilTheyComeBack()
        {
            yield return Boot();
            Transform victim = Find("Victim").transform;

            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("outside the configured absolute position/scale range"));
            victim.position = new Vector3(1e7f, 0f, 0f);
            yield return Frames(6);

            List<Finding> range = Of(ProfilerCategory.Movement);
            Assert.AreEqual(1, range.Count, string.Join("\n", _found.Select(f => f.Key)));
            StringAssert.StartsWith("move:range:", range[0].Key);
            Assert.AreEqual(AuditSeverity.Error, range[0].Severity);

            victim.position = Vector3.zero;
            yield return Frames(4);
            victim.position = new Vector3(1e7f, 0f, 0f);
            yield return Frames(4);

            var log = new ProfilerLog();
            foreach (Finding f in _found.Where(f => f.Category == ProfilerCategory.Movement)) log.Add(f, 1);
            Assert.AreEqual(1, log.Entries.Count, string.Join("\n", _found.Select(f => f.Category + " " + f.Key)));
            Assert.AreEqual(2, log.Entries[0].Count, "each new excursion counts in the same row");
            Assert.AreEqual(0, Of(ProfilerCategory.Tracking).Count(f => f.Key.StartsWith("tracking:clamp")), "the recorder's clamp note is folded into the row");
        }

        // ---- No false positives, cost, switches -----------------------------------------------

        [UnityTest]
        public IEnumerator OrdinaryActivityThroughTheHooks_NeverReports()
        {
            yield return Boot();
            GameObject source = Find("Src");
            Transform other = Find("Other").transform;
            Transform mover = Find("Victim").transform;

            var live = new List<GameObject>();
            var rng = new System.Random(7);
            for (int frame = 0; frame < 160; frame++)
            {
                yield return null;
                if (frame % 2 == 0) live.Add(Spawn(source, frame % 4 == 0 ? other : null));
                if (frame % 3 == 0 && live.Count > 3)
                {
                    GameObject go = live[rng.Next(live.Count)];
                    live.RemoveAll(c => c.transform.IsChildOf(go.transform)); // a destroyed parent takes its children along
                    HookedDestroy(go);
                }
                if (frame % 5 == 0 && live.Count > 0) HookedSetActive(live[rng.Next(live.Count)], frame % 10 == 0);
                if (frame % 7 == 0 && live.Count > 1) HookedSetParent(live[0].transform, live[1].transform);
                if (frame % 11 == 0 && live.Count > 1) HookedSetParent(live[0].transform, null);
                if (live.Count > 0) live[live.Count - 1].transform.position += new Vector3(0.1f, 0f, 0.05f);
                mover.position += new Vector3(0.2f, 0f, 0f);
                TickAndPoll();
            }

            Assert.AreEqual(0, _found.Count, string.Join("\n", _found.Select(f => f.Category + " " + f.Key + " path=" + f.ObjectPath + " frame=" + f.Frame + " now=" + Time.frameCount)) + "\n" + _ops);
        }

        [UnityTest]
        public IEnumerator DeltaPromotion_IsAnAuditEntry_NotAConsoleWarning()
        {
            yield return Boot();
            yield return Frames(2);

            var console = new List<string>();
            Application.LogCallback onLog = (message, _, _) => console.Add(message);
            Application.logMessageReceived += onLog;
            try
            {
                Find("Victim").transform.localPosition += new Vector3(20f, 0f, 0f); // far past the delta range
                TickAndPoll();
            }
            finally
            {
                Application.logMessageReceived -= onLog;
            }

            Finding f = _found.Single(x => x.Key == "tracking:promotion");
            StringAssert.Contains("Correctness is preserved", f.Message);
            Assert.IsFalse(console.Any(m => m.Contains("moved further")), string.Join("\n", console));
        }

        [UnityTest]
        public IEnumerator ConnectionEntries_ArriveWithoutABoundSession()
        {
            yield return Boot();
            _auditor.Unbind(); // the recorder is gone, the stop is still finishing

            MoodyBluesAudit.Report(AuditCategory.Connection, AuditSeverity.Info, "connection:closed", "closed");

            Finding f = _found.Single(x => x.Category == ProfilerCategory.Connection);
            Assert.AreEqual(AuditSeverity.Info, f.Severity);
            Assert.AreEqual("Streaming stopped", f.Title);
        }

        [UnityTest]
        public IEnumerator SteadyStatePolling_DoesNotAllocate()
        {
            yield return Boot();
            yield return Frames(20); // warm up

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                Manager.CaptureTickForTests();
                _auditor.Poll();
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.AreEqual(0, allocated, $"{allocated} bytes allocated by 100 polls");
        }

        [UnityTest]
        public IEnumerator TheRealProfiler_StartsStopsAndLeavesHashAndIdsUntouched()
        {
            var hashesOn = new List<string>();
            var hashesOff = new List<string>();
            string idsOn = null, idsOff = null;

            // ON: the profiler (player-loop step, audit hooks, probe object) exists while the scene loads.
            RuntimeProfiler.OverrideAuditingForTests(true);
            Assert.IsTrue(RuntimeProfiler.IsRunning);
            Assert.IsTrue(MoodyBluesAudit.Enabled);
            yield return Boot(bindAuditor: false);
            yield return null;
            yield return null;
            Assert.IsTrue(RuntimeProfiler.Auditor.IsBoundTo(Manager), "the loop step bound the auditor to the session");
            Assert.Greater(RuntimeProfiler.Auditor.LastCosts.TotalMs, 0.0);
            hashesOn.Add(Manager.StructuralHash);
            hashesOn.Add(Manager.SceneHash);
            idsOn = DescribeIds();
            int usedOn = Manager.IdsUsed;
            Assert.AreEqual(0, RuntimeProfiler.Log.Entries.Count(e => e.Severity > AuditSeverity.Info), "a clean scene: nothing to report");

            // A raw change reaches the real log through the real loop step.
            var raw = new GameObject("LoopRaw");
            yield return null;
            yield return null;
            Assert.IsTrue(RuntimeProfiler.Log.Entries.Any(e => e.Category == ProfilerCategory.Created && e.ObjectPath.EndsWith("LoopRaw")));
            Object.Destroy(raw);

            // OFF: nothing is polled, hooks are inert.
            RuntimeProfiler.OverrideAuditingForTests(false);
            Assert.IsFalse(RuntimeProfiler.IsRunning);
            Assert.IsFalse(MoodyBluesAudit.Enabled);
            Assert.IsNull(RuntimeProfiler.Auditor);
            int rows = RuntimeProfiler.Log.Entries.Count;
            var raw2 = new GameObject("AfterOff");
            yield return null;
            yield return null;
            Assert.AreEqual(rows, RuntimeProfiler.Log.Entries.Count, "off means nothing is audited");
            Object.Destroy(raw2);

            // Same scene again, profiler off.
            foreach (GameObject r in TestScene.GetRootGameObjects()) Object.Destroy(r);
            yield return null;
            Manager = null;
            yield return Boot(bindAuditor: false);
            hashesOff.Add(Manager.StructuralHash);
            hashesOff.Add(Manager.SceneHash);
            idsOff = DescribeIds();

            CollectionAssert.AreEqual(hashesOff, hashesOn, "the profiler must not change the scene hash");
            Assert.AreEqual(idsOff, idsOn, "nor the ObjectIDs");
            Assert.AreEqual(Manager.IdsUsed, usedOn);
        }

        private string DescribeIds()
        {
            var parts = new List<string>();
            Dictionary<ushort, Transform>.Enumerator e = Manager.EnumerateTracked();
            while (e.MoveNext()) parts.Add(e.Current.Key + "=" + e.Current.Value.name);
            parts.Sort(StringComparer.Ordinal);
            return string.Join(",", parts);
        }

        // ---- Measured cost at 5000 objects ---------------------------------------------------

        [UnityTest]
        [Timeout(300000)]
        public IEnumerator Cost_5000Roots() => MeasureCost("5000 roots", roots: 4999, children: 0);

        [UnityTest]
        [Timeout(300000)]
        public IEnumerator Cost_5000ObjectsUnderOneRoot() => MeasureCost("5000 under one root", roots: 0, children: 4998);

        [UnityTest]
        [Timeout(300000)]
        public IEnumerator Cost_10000Objects_5000Roots_And5000Children() => MeasureCost("5000 roots + 5000 children", roots: 5000, children: 5000);

        private IEnumerator MeasureCost(string label, int roots, int children)
        {
            for (int i = 0; i < roots; i++) _strays.Add(new GameObject("R" + i));
            var deep = new GameObject("Deep");
            _strays.Add(deep);
            for (int i = 0; i < children; i++) new GameObject("C" + i).transform.SetParent(deep.transform, false);
            AddManager(deep.transform); // one more tracked object
            yield return null;
            Manager.AttachStreamerForTests(Streamer);
            AttachAuditor();
            yield return Frames(5);

            int tracked = Manager.TrackedCount;
            const int N = 200;
            double hierarchy = Measure(N, () => _auditor.PollHierarchyOnly());
            double active = Measure(N, () => _auditor.PollActiveOnly());
            double movement = MeasureMovement(N);

            // A single unhooked creation: the changed root is walked once.
            var raw = new GameObject("CostRaw");
            raw.transform.SetParent(deep.transform, false);
            double rescan = Measure(1, () => _auditor.PollHierarchyOnly());
            double afterRescan = Measure(N, () => _auditor.PollHierarchyOnly());

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 50; i++) { Manager.CaptureTickForTests(); _auditor.Poll(); }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            string line =
                $"PROFILER COST [{label}] tracked={tracked} roots={_auditor.WatchedRootCount}: hierarchy={hierarchy:0.000} ms, active={active:0.000} ms, " +
                $"movement={movement:0.000} ms (per capture tick), one-root rescan={rescan:0.000} ms, hierarchy afterwards={afterRescan:0.000} ms, 50-poll alloc={allocated} B";
            TestContext.Out.WriteLine(line);
            UnityEngine.Debug.Log(line);

            Assert.Greater(tracked, roots + children);
            Assert.Less(hierarchy + active + movement, 25.0, "pathologically slow");
            Assert.AreEqual(0, allocated, "no allocation at steady state");
            Assert.AreEqual(1, Of(ProfilerCategory.Created).Count, "the one raw object, once");
        }

        private static double Measure(int n, Action poll)
        {
            poll(); // warm
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < n; i++) poll();
            return (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency / n;
        }

        private double MeasureMovement(int n)
        {
            double total = 0;
            for (int i = 0; i < n + 1; i++)
            {
                Manager.CaptureTickForTests(); // makes the poll judge
                long start = Stopwatch.GetTimestamp();
                _auditor.PollMovementOnly();
                if (i > 0) total += (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            }
            return total / n;
        }
    }
}
