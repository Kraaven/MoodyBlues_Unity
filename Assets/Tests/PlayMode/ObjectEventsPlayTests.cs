using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.PlayMode
{
    /// <summary>Spawn registration, destroy rules and the ghost-spawn fix, driven through ObjectEvents.</summary>
    [TestFixture]
    public sealed class ObjectEventsPlayTests : SessionFixture
    {
        private readonly List<AuditEntry> _audit = new();

        private void CollectAudit()
        {
            _audit.Clear();
            MoodyBluesAudit.Enabled = true;
            MoodyBluesAudit.Reported += _audit.Add;
        }

        [TearDown]
        public void Unsubscribe()
        {
            // Each test run adds at most one subscriber; Enabled is reset by the fixture.
            MoodyBluesAudit.Reported -= _audit.Add;
        }

        private GameObject Spawn(GameObject prefab, Transform parent = null)
        {
            GameObject clone = null;
            ObjectEvents.BeginSpawn();
            try { clone = parent != null ? Object.Instantiate(prefab, parent) : Object.Instantiate(prefab); }
            finally { ObjectEvents.EndSpawn(prefab, clone); }
            return clone;
        }

        [UnityTest]
        public IEnumerator SpawnThenRawDestroyBeforeTheFirstTick_EmitsDeleteObject()
        {
            GameObject root = Inactive("Root");
            GameObject source = Child("Src", root.transform);
            Child("Kid", source.transform);
            AddRuntimeManager(root.transform, source);
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;
            Manager.AttachStreamerForTests(Streamer);

            GameObject clone = Spawn(source);
            Assert.IsTrue(Manager.TryGetIdForTransform(clone.transform, out ushort id));

            Object.Destroy(clone); // raw: the recorder is not told
            yield return null;
            Manager.CaptureTickForTests();

            List<WireEvent> events = Buffered();
            Assert.IsTrue(events.Exists(e => e.Type == (byte)Serializer.EventType.DeleteObject && e.Id == id), "the ghost spawn must be deleted");
            Assert.IsFalse(Manager.TryGetTransform(id, out _));
            Assert.IsFalse(Manager.IsSpawnPart((ushort)(id + 1)), "spawn bookkeeping is cleaned too");
        }

        [UnityTest]
        public IEnumerator Destroying_EmitsTopmostTrackedOnly_AndNothingAfterwards()
        {
            GameObject root = Inactive("Root");
            GameObject parent = Child("Parent", root.transform);
            GameObject child = Child("Child", parent.transform);
            GameObject other = Child("Other", root.transform);
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;
            Manager.AttachStreamerForTests(Streamer);

            ushort parentId = IdOf(parent.transform);
            ObjectEvents.Destroying(parent);
            List<WireEvent> events = Buffered();
            Assert.AreEqual(1, Count(events, Serializer.EventType.DeleteObject), "one DeleteObject for the subtree");
            Assert.AreEqual(parentId, events.Find(e => e.Type == (byte)Serializer.EventType.DeleteObject).Id);
            Assert.IsFalse(Manager.TryGetIdForTransform(child.transform, out _), "the subtree is unregistered");

            int length = Streamer.PeekBufferedForTests().Length;
            ObjectEvents.ActiveChanged(parent);
            ObjectEvents.ParentChanged(child.transform);
            ObjectEvents.Destroying(parent);
            ObjectEvents.Destroying(child);
            Assert.AreEqual(length, Streamer.PeekBufferedForTests().Length, "nothing more may be emitted for a destroyed object");

            ObjectEvents.Destroying(other);
            Assert.AreEqual(2, Count(Buffered(), Serializer.EventType.DeleteObject));
            Object.Destroy(parent);
            Object.Destroy(other);
        }

        [UnityTest]
        public IEnumerator DestroyScheduled_EmitsNothingNow_AndTheSweepDeletesLater()
        {
            GameObject root = Inactive("Root");
            GameObject victim = Child("Victim", root.transform);
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;
            Manager.AttachStreamerForTests(Streamer);
            CollectAudit();

            ushort id = IdOf(victim.transform);
            ObjectEvents.DestroyScheduled(victim);
            Object.Destroy(victim, 0.05f);
            Assert.AreEqual(0, Count(Buffered(), Serializer.EventType.DeleteObject));

            yield return new WaitForSeconds(0.3f);
            Manager.CaptureTickForTests();

            Assert.IsTrue(Buffered().Exists(e => e.Type == (byte)Serializer.EventType.DeleteObject && e.Id == id));
            Assert.IsTrue(_audit.Exists(a => a.Category == AuditCategory.Destroyed && a.Severity == AuditSeverity.Info), "a scheduled destroy is expected");
            Assert.IsFalse(_audit.Exists(a => a.Category == AuditCategory.Destroyed && a.Severity == AuditSeverity.Warning));
        }

        [UnityTest]
        public IEnumerator UnhookedDestroy_IsSweptAndAudited()
        {
            GameObject root = Inactive("Root");
            GameObject victim = Child("Victim", root.transform);
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;
            Manager.AttachStreamerForTests(Streamer);
            CollectAudit();

            ushort id = IdOf(victim.transform);
            Object.Destroy(victim);
            yield return null;
            Manager.CaptureTickForTests();

            Assert.IsTrue(Buffered().Exists(e => e.Type == (byte)Serializer.EventType.DeleteObject && e.Id == id), "the sweep must still send DeleteObject");
            Assert.IsTrue(_audit.Exists(a => a.Category == AuditCategory.Destroyed && a.Severity == AuditSeverity.Warning));
        }

        [UnityTest]
        public IEnumerator NestedSpawnInAwake_DoesNotBreakTheOuterCloneStructure()
        {
            GameObject root = Inactive("Root");
            GameObject outerSource = Child("Outer", root.transform);
            Child("OuterKid", outerSource.transform);
            outerSource.AddComponent<TestNestedSpawner>();
            GameObject innerSource = Child("Inner", root.transform);
            AddRuntimeManager(root.transform, outerSource, innerSource);
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;
            Manager.AttachStreamerForTests(Streamer);

            TestNestedSpawner.Child = innerSource;
            TestNestedSpawner.Armed = true;
            GameObject outer;
            try { outer = Spawn(outerSource); }
            finally { TestNestedSpawner.Armed = false; }

            // A mismatch would have logged an error, which fails the test; check the IDs too.
            ushort outerId = IdOf(outer.transform);
            Assert.IsTrue(Manager.TryGetSpawnSubtree(outerId, out SceneWalk.Node[] nodes), "the outer clone's whole subtree is registered");
            Assert.AreEqual(2, nodes.Length);

            Transform inner = null;
            foreach (Transform t in outer.transform) if (t.name.StartsWith("Inner")) inner = t;
            Assert.IsNotNull(inner, "the nested clone exists under the outer one");
            Assert.AreEqual((ushort)(outerId + 2), IdOf(inner), "nested clones register after the outer block");

            List<WireEvent> spawns = Buffered().FindAll(e => e.Type == (byte)Serializer.EventType.InstantiateObject);
            Assert.AreEqual(2, spawns.Count);
            Assert.AreEqual(outerId, spawns[0].Id, "outermost first");
            Assert.AreEqual(outerId, spawns[1].Parent, "the nested clone's parent is the outer clone");
        }

        [UnityTest]
        public IEnumerator SpawnOfAnUnlibraryPrefab_IsAuditedAndNotRecorded()
        {
            GameObject root = Inactive("Root");
            GameObject sceneObject = Child("SceneThing", root.transform);
            AddRuntimeManager(root.transform);
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;
            Manager.AttachStreamerForTests(Streamer);
            CollectAudit();

            GameObject cloneOfSceneObject = Spawn(sceneObject);
            Assert.IsFalse(Manager.TryGetIdForTransform(cloneOfSceneObject.transform, out _));
            Assert.IsTrue(_audit.Exists(a => a.Category == AuditCategory.Created && a.Severity == AuditSeverity.Warning));

            var ball = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Samples/Prefabs/Ball.prefab");
            Assert.IsNotNull(ball);
            GameObject cloneOfPrefab = Spawn(ball);
            Assert.IsFalse(Manager.TryGetIdForTransform(cloneOfPrefab.transform, out _));
            Assert.IsTrue(_audit.Exists(a => a.Category == AuditCategory.Created && a.Severity == AuditSeverity.Error && a.Message.Contains("prefab library")));
            Assert.AreEqual(0, Count(Buffered(), Serializer.EventType.InstantiateObject));
        }

        [UnityTest]
        public IEnumerator LiveSpawn_EmitsInstantiate_AndACopyOfALiveSpawnIsRecorded()
        {
            GameObject root = Inactive("Root");
            GameObject source = Child("Src", root.transform);
            Child("Kid", source.transform);
            AddRuntimeManager(root.transform, source);
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;
            Manager.AttachStreamerForTests(Streamer);
            Assert.IsTrue(Manager.TryGetTemplate(source, out PrefabTemplate template));

            GameObject first = Spawn(source);
            GameObject second = Spawn(first); // a copy of a live spawn that still matches its template

            List<WireEvent> spawns = Buffered().FindAll(e => e.Type == (byte)Serializer.EventType.InstantiateObject);
            Assert.AreEqual(2, spawns.Count);
            Assert.AreEqual(template.RootId, spawns[0].Template);
            Assert.AreEqual(template.RootId, spawns[1].Template);
            Assert.AreEqual(IdOf(second.transform), spawns[1].Id);
        }
    }
}
