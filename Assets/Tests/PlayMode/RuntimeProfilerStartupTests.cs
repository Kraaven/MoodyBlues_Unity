using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using MoodyBlues.EditorTools.RuntimeProfiler;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.PlayMode
{
    /// <summary>Runs a callback in Awake and another in Start, like a game script of the first frame.</summary>
    public sealed class ProfilerActor : MonoBehaviour
    {
        public static Action OnAwake;
        public static Action OnStart;

        private void Awake() => OnAwake?.Invoke();
        private void Start() => OnStart?.Invoke();
    }

    /// <summary>
    /// The real profiler (player-loop step, audit hooks) against scenes whose scripts misbehave in
    /// Awake and Start: the first frame of a scene must be audited too.
    /// </summary>
    [TestFixture]
    public sealed class RuntimeProfilerStartupTests : SessionFixture
    {
        private GameObject _victim;
        private GameObject _other;
        private GameObject _source;
        private readonly System.Collections.Generic.List<GameObject> _raw = new();

        [UnitySetUp]
        public IEnumerator Arm()
        {
            RuntimeProfiler.OverrideAuditingForTests(true);
            RuntimeProfiler.Log.Clear();
            yield return null;
        }

        [UnityTearDown]
        public IEnumerator Disarm()
        {
            ProfilerActor.OnAwake = null;
            ProfilerActor.OnStart = null;
            foreach (GameObject go in _raw) if (go != null) Object.Destroy(go);
            _raw.Clear();
            RuntimeProfiler.OverrideAuditingForTests(null);
            RuntimeProfiler.Log.Clear();
            yield return null;
        }

        private IEnumerator Load(string suffix = "")
        {
            GameObject root = Inactive("Root" + suffix);
            _victim = Child("Victim", root.transform);
            _other = Child("Other", root.transform);
            _source = Child("Src", root.transform);
            Child("SrcKid", _source.transform);
            Child("Actor", root.transform).AddComponent<ProfilerActor>();
            AddRuntimeManager(root.transform, _source);
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;
            yield return null;
            yield return null;
            yield return null;
        }

        private static LogEntry[] Rows(ProfilerCategory category) =>
            RuntimeProfiler.Log.Entries.Where(e => e.Category == category).ToArray();

        private static string Dump() =>
            string.Join("\n", RuntimeProfiler.Log.Entries.Where(e => e.Category != ProfilerCategory.Setup).Select(e => $"{e.Severity} {e.Category} {e.Key} x{e.Count}"));

        private void Phase(bool inAwake, Action action)
        {
            if (inAwake) ProfilerActor.OnAwake = action;
            else ProfilerActor.OnStart = action;
        }

        [UnityTest]
        public IEnumerator UnlistedPrefabSpawned_InAwakeOrStart_IsLoggedOnceAsAnError([Values(true, false)] bool inAwake)
        {
            var ball = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Samples/Prefabs/Ball.prefab");
            Assert.IsNotNull(ball);
            Phase(inAwake, () =>
            {
                GameObject clone = null;
                ObjectEvents.BeginSpawn();
                try { clone = Object.Instantiate(ball); }
                finally { ObjectEvents.EndSpawn(ball, clone); }
                _raw.Add(clone);
            });

            yield return Load();

            LogEntry[] created = Rows(ProfilerCategory.Created);
            Assert.AreEqual(1, created.Length, Dump());
            Assert.AreEqual(AuditSeverity.Error, created[0].Severity);
            Assert.AreEqual(1, created[0].Count);
            StringAssert.StartsWith("created:prefab:", created[0].Key);
        }

        [UnityTest]
        public IEnumerator RawCreate_InAwakeOrStart_IsLoggedOnce([Values(true, false)] bool inAwake)
        {
            Phase(inAwake, () => _raw.Add(new GameObject("RawFirstFrame")));

            yield return Load();

            LogEntry[] created = Rows(ProfilerCategory.Created);
            Assert.AreEqual(1, created.Length, Dump());
            Assert.AreEqual(1, created[0].Count);
            StringAssert.EndsWith("RawFirstFrame", created[0].ObjectPath);
        }

        [UnityTest]
        public IEnumerator RawSetActive_InAwakeOrStart_IsLoggedOnce([Values(true, false)] bool inAwake)
        {
            Phase(inAwake, () => _victim.SetActive(false));
            yield return Load();
            Assert.AreEqual(1, Rows(ProfilerCategory.Active).Length, Dump());
            Assert.AreEqual(1, Rows(ProfilerCategory.Active)[0].Count);
        }

        [UnityTest]
        public IEnumerator RawSetParent_InAwakeOrStart_IsLoggedOnce([Values(true, false)] bool inAwake)
        {
            Phase(inAwake, () => _victim.transform.SetParent(_other.transform, true));
            yield return Load();
            Assert.AreEqual(1, Rows(ProfilerCategory.Parent).Length, Dump());
            Assert.AreEqual(1, Rows(ProfilerCategory.Parent)[0].Count);
        }

        [UnityTest]
        public IEnumerator RawDestroy_InAwakeOrStart_IsLoggedOnce([Values(true, false)] bool inAwake)
        {
            Phase(inAwake, () => Object.Destroy(_victim));
            yield return Load();
            Assert.AreEqual(1, Rows(ProfilerCategory.Destroyed).Length, Dump());
            Assert.AreEqual(1, Rows(ProfilerCategory.Destroyed)[0].Count);
        }

        [UnityTest]
        public IEnumerator ACleanScene_ReportsNothingOnItsFirstFrames()
        {
            yield return Load();
            Assert.AreEqual(string.Empty, Dump());
        }

        [UnityTest]
        public IEnumerator ASecondSceneLoad_IsAudited_WithoutAStaleBinding()
        {
            yield return Load("1");
            MoodyBluesSessionManager first = Manager;
            Assert.AreEqual(string.Empty, Dump());

            foreach (GameObject r in TestScene.GetRootGameObjects()) Object.Destroy(r);
            yield return null;
            Assert.IsNull(MoodyBluesSessionManager.Instance);

            Phase(true, () => _raw.Add(new GameObject("SecondSceneRaw")));
            yield return Load("2");

            Assert.AreNotSame(first, Manager);
            Assert.IsTrue(RuntimeProfiler.Auditor.IsBoundTo(Manager), "bound to the new session, not the old one");
            LogEntry[] created = Rows(ProfilerCategory.Created);
            Assert.AreEqual(1, created.Length, Dump());
            StringAssert.EndsWith("SecondSceneRaw", created[0].ObjectPath);
        }

        [Test]
        public void TheEngine_StartedBeforeTheFirstSceneLoaded()
        {
            // Proof that the RuntimeInitializeOnLoadMethod in the editor assembly runs in Play mode.
            Assert.AreEqual("BeforeSceneLoad", RuntimeProfiler.FirstStartSource);
        }
    }
}