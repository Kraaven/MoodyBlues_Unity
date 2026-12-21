using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.PlayMode
{
    /// <summary>Creates a child with the hooked constructor in Awake, like a component that builds its own parts.</summary>
    public sealed class TestCreatorInAwake : MonoBehaviour
    {
        private void Awake()
        {
            GameObject inner = MoodyBluesObjects.NewGameObject("Inner");
            inner.transform.SetParent(transform, false);
            inner.transform.localPosition = new Vector3(2f, 0f, 0f);
        }
    }

    /// <summary>
    /// Objects the recorder has no prefab for: new GameObject, CreatePrimitive, and parents it had to
    /// invent. Events are decoded and replayed into a small receiver, and world positions compared.
    /// </summary>
    [TestFixture]
    public sealed class EmptyObjectPlayTests : SessionFixture
    {
        private const float Tolerance = 0.1f;
        private readonly List<AuditEntry> _audit = new();

        // Positions only (rotations stay identity in these tests).
        private sealed class Replica
        {
            public readonly Dictionary<ushort, (ushort Parent, Vector3 Position)> Nodes = new();

            public void Apply(List<WireEvent> events)
            {
                foreach (WireEvent e in events)
                {
                    if (e.Type == (byte)Serializer.EventType.InstantiateObject)
                    {
                        Serializer.TryDecodeInstantiatePose(e.Raw, out Vector3 p, out _, out _);
                        Nodes[e.Id] = (e.Parent, p);
                    }
                    else if (e.Type == (byte)Serializer.EventType.ReparentObject || e.IsTransform)
                    {
                        if (!Nodes.TryGetValue(e.Id, out var node)) continue;
                        Serializer.TryApplyTransformEvent(e.Raw, node.Position, Quaternion.identity, Vector3.one, out Vector3 p, out _, out _);
                        Nodes[e.Id] = (e.Type == (byte)Serializer.EventType.ReparentObject ? e.Parent : node.Parent, p);
                    }
                    else if (e.Type == (byte)Serializer.EventType.DeleteObject) Nodes.Remove(e.Id);
                }
            }

            public Vector3 World(ushort id)
            {
                Vector3 world = Vector3.zero;
                for (int guard = 0; id != 0 && guard < 64; guard++)
                {
                    (ushort parent, Vector3 position) = Nodes[id];
                    world += position;
                    id = parent;
                }
                return world;
            }
        }

        private Replica FromLoad()
        {
            var replica = new Replica();
            foreach (GameObject root in TestScene.GetRootGameObjects()) Seed(replica, root.transform);
            return replica;
        }

        private void Seed(Replica replica, Transform t)
        {
            if (Manager.TryGetIdForTransform(t, out ushort id))
            {
                ushort parent = 0;
                if (t.parent != null) Manager.TryGetIdForTransform(t.parent, out parent);
                replica.Nodes[id] = (parent, t.localPosition);
            }
            for (int i = 0; i < t.childCount; i++) Seed(replica, t.GetChild(i));
        }

        private static void AreNear(Vector3 expected, Vector3 actual, string what) =>
            Assert.Less(Vector3.Distance(expected, actual), Tolerance, $"{what}: expected {expected}, replay has {actual}");

        private void CollectAudit()
        {
            _audit.Clear();
            MoodyBluesAudit.Enabled = true;
            MoodyBluesAudit.Reported += _audit.Add;
        }

        [TearDown]
        public void Unsubscribe() => MoodyBluesAudit.Reported -= _audit.Add;

        private GameObject Spawn(GameObject prefab, Transform parent = null)
        {
            GameObject clone = null;
            ObjectEvents.BeginSpawn();
            try { clone = parent != null ? Object.Instantiate(prefab, parent) : Object.Instantiate(prefab); }
            finally { ObjectEvents.EndSpawn(prefab, clone); }
            return clone;
        }

        private IEnumerator Boot(out GameObject root, out GameObject source, out GameObject tracked, bool withHost = true)
        {
            root = Inactive("Root");
            source = Child("Src", root.transform);
            tracked = Child("X", root.transform, new Vector3(1f, 0f, 0f));
            if (withHost) AddRuntimeManager(root.transform, source);
            AddManager(root.transform);
            GameObject r = root;
            return Activate(r);
        }

        private IEnumerator Activate(GameObject root)
        {
            root.SetActive(true);
            yield return null;
            Manager.AttachStreamerForTests(Streamer);
        }

        private List<WireEvent> Spawns() => Buffered().FindAll(e => e.Type == (byte)Serializer.EventType.InstantiateObject);

        [UnityTest]
        public IEnumerator NewGameObject_IsRecordedAsAnEmptySpawn_AndItsMovesAreReplayed()
        {
            yield return Boot(out _, out _, out _);
            Replica replica = FromLoad();
            ushort emptyId = Manager.EmptyTemplate.RootId;

            GameObject container = MoodyBluesObjects.NewGameObject("Container");
            ushort id = IdOf(container.transform);
            container.transform.position = new Vector3(3f, 0f, 0f);
            yield return null;
            Manager.CaptureTickForTests();
            container.transform.position = new Vector3(10f, 2f, 0f);
            yield return null;
            Manager.CaptureTickForTests();

            List<WireEvent> spawns = Spawns();
            Assert.AreEqual(1, spawns.Count);
            Assert.AreEqual(emptyId, spawns[0].Template);
            Assert.AreEqual(id, spawns[0].Id);
            Assert.AreEqual(0, spawns[0].Parent);

            replica.Apply(Buffered());
            AreNear(new Vector3(10f, 2f, 0f), replica.World(id), "the container");
        }

        [UnityTest]
        public IEnumerator PrefabSpawnedUnderNewGameObject_FollowsTheMovingContainer()
        {
            yield return Boot(out _, out GameObject source, out _);
            Replica replica = FromLoad();

            GameObject container = MoodyBluesObjects.NewGameObject("Container");
            container.transform.position = new Vector3(5f, 0f, 0f);
            GameObject clone = null;
            ObjectEvents.BeginSpawn();
            try
            {
                clone = Object.Instantiate(source, container.transform);
                clone.transform.localPosition = new Vector3(1f, 0f, 0f);
            }
            finally { ObjectEvents.EndSpawn(source, clone); }

            ushort containerId = IdOf(container.transform), cloneId = IdOf(clone.transform);
            WireEvent spawn = Spawns().Find(e => e.Id == cloneId);
            Assert.AreEqual(containerId, spawn.Parent, "the clone is announced under the real parent, not the scene root");

            yield return null;
            Manager.CaptureTickForTests();
            container.transform.position = new Vector3(20f, 0f, 0f);
            yield return null;
            Manager.CaptureTickForTests();

            replica.Apply(Buffered());
            AreNear(clone.transform.position, replica.World(cloneId), "the clone follows the container");
            AreNear(new Vector3(21f, 0f, 0f), replica.World(cloneId), "the clone's world position");
        }

        // A parent (and grandparent) built where the hooks cannot see: a tracked object put under it
        // registers both, topmost first, and later moves of the top reach the child.
        private IEnumerator BuildUnhookedParents(bool reportReparent, System.Action<Transform, Transform, Transform> done)
        {
            yield return Boot(out _, out _, out GameObject x);
            var grand = new GameObject("Grand");
            var parent = new GameObject("Parent");
            Assert.IsFalse(Manager.TryGetIdForTransform(grand.transform, out _), "built outside the hooks");
            grand.transform.position = new Vector3(20f, 0f, 0f);
            parent.transform.SetParent(grand.transform, false);
            parent.transform.localPosition = new Vector3(5f, 0f, 0f);

            x.transform.SetParent(parent.transform, worldPositionStays: true);
            if (reportReparent) ObjectEvents.ParentChanged(x.transform);
            done(x.transform, parent.transform, grand.transform);
        }

        [UnityTest]
        public IEnumerator ReparentUnderUntrackedParentWithGrandparent_RegistersBothTopmostFirst()
        {
            Transform x = null, parent = null, grand = null;
            yield return BuildUnhookedParents(true, (a, b, c) => { x = a; parent = b; grand = c; });
            Replica replica = FromLoad(); // seeded after the fact: X and the manager are the only load objects
            replica.Nodes[IdOf(x)] = (0, new Vector3(1f, 0f, 0f));

            ushort grandId = IdOf(grand), parentId = IdOf(parent), xId = IdOf(x);
            Assert.Less(grandId, parentId, "topmost first");

            List<WireEvent> events = Buffered();
            int grandSpawn = events.FindIndex(e => e.Type == (byte)Serializer.EventType.InstantiateObject && e.Id == grandId);
            int parentSpawn = events.FindIndex(e => e.Type == (byte)Serializer.EventType.InstantiateObject && e.Id == parentId);
            int reparent = events.FindIndex(e => e.Type == (byte)Serializer.EventType.ReparentObject && e.Id == xId);
            Assert.That(grandSpawn, Is.GreaterThanOrEqualTo(0).And.LessThan(parentSpawn));
            Assert.Less(parentSpawn, reparent);
            Assert.AreEqual(Manager.EmptyTemplate.RootId, events[grandSpawn].Template);
            Assert.AreEqual(grandId, events[parentSpawn].Parent);
            Assert.AreEqual(parentId, events[reparent].Parent);

            replica.Apply(events);
            AreNear(x.position, replica.World(xId), "X keeps its world position");

            // The grandparent moves: the child follows in the replay.
            grand.position = new Vector3(30f, 0f, 0f);
            yield return null;
            Manager.CaptureTickForTests();
            replica.Apply(Buffered());
            AreNear(x.position, replica.World(xId), "X follows the grandparent");
        }

        [UnityTest]
        public IEnumerator LiveRecordingAndALaterSnapshot_DescribeTheSameScene()
        {
            Transform x = null, parent = null, grand = null;
            yield return BuildUnhookedParents(true, (a, b, c) => { x = a; parent = b; grand = c; });
            ushort xId = IdOf(x), parentId = IdOf(parent), grandId = IdOf(grand);

            var live = new Replica();
            live.Nodes[xId] = (0, new Vector3(1f, 0f, 0f));
            live.Apply(Buffered());

            var fresh = new MoodyBluesStreamer(new System.Uri("ws://localhost:1/stream"), "t", 40f);
            Manager.WriteStartSnapshot(fresh);
            var snapshot = new Replica();
            snapshot.Nodes[xId] = (0, new Vector3(1f, 0f, 0f));
            snapshot.Apply(Decode(fresh.PeekBufferedForTests()));
            fresh.Dispose();

            foreach (ushort id in new[] { xId, parentId, grandId })
            {
                AreNear(live.World(id), snapshot.World(id), $"object {id}");
                Assert.AreEqual(live.Nodes[id].Parent, snapshot.Nodes[id].Parent, $"parent of {id}");
            }
        }

        [UnityTest]
        public IEnumerator ReparentDoneBehindTheHooks_IsDescribedByTheSnapshot()
        {
            Transform x = null, parent = null, grand = null;
            yield return BuildUnhookedParents(false, (a, b, c) => { x = a; parent = b; grand = c; });
            Assert.IsFalse(Manager.TryGetIdForTransform(parent, out _), "nothing told the recorder");

            var fresh = new MoodyBluesStreamer(new System.Uri("ws://localhost:1/stream"), "t", 40f);
            Manager.WriteStartSnapshot(fresh);
            ushort xId = IdOf(x);
            var replica = new Replica();
            replica.Nodes[xId] = (0, new Vector3(1f, 0f, 0f));
            replica.Apply(Decode(fresh.PeekBufferedForTests()));
            fresh.Dispose();

            AreNear(x.position, replica.World(xId), "X keeps its world position");
            Assert.AreEqual(IdOf(parent), replica.Nodes[xId].Parent);
            Assert.AreEqual(IdOf(grand), replica.Nodes[IdOf(parent)].Parent);
        }

        [UnityTest]
        public IEnumerator CreatePrimitive_IsRecordedAsEmpty_WithAnAuditNote()
        {
            yield return Boot(out _, out _, out _);
            CollectAudit();

            GameObject cube = MoodyBluesObjects.CreatePrimitive(PrimitiveType.Cube);
            ushort id = IdOf(cube.transform);
            Assert.AreEqual(Manager.EmptyTemplate.RootId, Spawns().Find(e => e.Id == id).Template);
            Assert.IsTrue(_audit.Exists(a => a.Key == "created:primitive" && a.Severity == AuditSeverity.Info && a.Message.Contains("invisible")));
            Assert.IsFalse(_audit.Exists(a => a.Severity != AuditSeverity.Info), "nothing to warn about");
        }

        [UnityTest]
        public IEnumerator CloneOfAnEmpty_IsAnEmptyWithEmptyDescendants_AndNoStructureError()
        {
            yield return Boot(out _, out _, out _);

            GameObject container = MoodyBluesObjects.NewGameObject("Container");
            GameObject kid = MoodyBluesObjects.NewGameObject("Kid");
            kid.transform.SetParent(container.transform, false);
            ObjectEvents.ParentChanged(kid.transform);
            kid.transform.localPosition = new Vector3(2f, 0f, 0f);
            container.transform.position = new Vector3(4f, 0f, 0f);
            yield return null;
            Manager.CaptureTickForTests();

            GameObject clone = Spawn(container); // a LogError here fails the test

            ushort cloneId = IdOf(clone.transform), cloneKidId = IdOf(clone.transform.GetChild(0));
            List<WireEvent> spawns = Spawns();
            Assert.AreEqual(4, spawns.Count, "two originals and two clones");
            WireEvent rootSpawn = spawns.Find(e => e.Id == cloneId);
            WireEvent kidSpawn = spawns.Find(e => e.Id == cloneKidId);
            Assert.AreEqual(Manager.EmptyTemplate.RootId, rootSpawn.Template);
            Assert.AreEqual(Manager.EmptyTemplate.RootId, kidSpawn.Template);
            Assert.AreEqual(cloneId, kidSpawn.Parent);
            Assert.Less(cloneId, cloneKidId);

            var replica = new Replica();
            replica.Apply(Buffered());
            AreNear(clone.transform.GetChild(0).position, replica.World(cloneKidId), "the cloned child");
        }

        [UnityTest]
        public IEnumerator CreationInsideAnAwake_IsRegisteredAfterTheObjectThatMadeIt()
        {
            yield return Boot(out _, out _, out _);

            GameObject outer = MoodyBluesObjects.NewGameObject("Outer", typeof(TestCreatorInAwake));
            ushort outerId = IdOf(outer.transform);
            ushort innerId = IdOf(outer.transform.GetChild(0));

            List<WireEvent> spawns = Spawns();
            Assert.AreEqual(2, spawns.Count);
            Assert.AreEqual(outerId, spawns[0].Id, "the outer object first");
            Assert.AreEqual(innerId, spawns[1].Id);
            Assert.AreEqual(outerId, spawns[1].Parent);
        }

        [UnityTest]
        public IEnumerator SceneWithoutAHost_KeepsAuditingNewGameObject()
        {
            yield return Boot(out _, out _, out _, withHost: false);
            CollectAudit();
            Assert.IsNull(Manager.EmptyTemplate);

            GameObject go = MoodyBluesObjects.NewGameObject("Lost");
            Assert.IsFalse(Manager.TryGetIdForTransform(go.transform, out _));
            Assert.AreEqual(0, Spawns().Count);
            Assert.IsTrue(_audit.Exists(a => a.Category == AuditCategory.Created && a.Severity == AuditSeverity.Warning));
        }

        [UnityTest]
        public IEnumerator AddingARectTransform_KeepsTheObjectAndItsID_WithoutAWarning()
        {
            yield return Boot(out _, out _, out GameObject x);
            CollectAudit();

            GameObject ui = MoodyBluesObjects.NewGameObject("Ui");
            ushort id = IdOf(ui.transform);
            Transform before = ui.transform;
            ui.AddComponent<RectTransform>();
            Assert.IsTrue(before == null, "the Transform was replaced");
            yield return null;
            Manager.CaptureTickForTests();
            yield return null;
            Manager.CaptureTickForTests();

            Assert.IsTrue(Manager.TryGetTransform(id, out Transform now));
            Assert.IsInstanceOf<RectTransform>(now);
            Assert.AreEqual(id, IdOf(ui.transform));
            Assert.IsFalse(Buffered().Exists(e => e.Type == (byte)Serializer.EventType.DeleteObject), "no delete");
            Assert.IsFalse(_audit.Exists(a => a.Category == AuditCategory.Destroyed));

            // Something tracked put under it is parented to the same ID, not to a second object.
            x.transform.SetParent(ui.transform, false);
            ObjectEvents.ParentChanged(x.transform);
            WireEvent reparent = Buffered().Find(e => e.Type == (byte)Serializer.EventType.ReparentObject);
            Assert.AreEqual(id, reparent.Parent);
            Assert.AreEqual(1, Spawns().Count);

            // It is still sampled after the swap.
            ui.transform.position = new Vector3(7f, 0f, 0f);
            yield return null;
            Manager.CaptureTickForTests();
            var replica = new Replica();
            replica.Apply(Buffered());
            AreNear(new Vector3(7f, 0f, 0f), replica.World(id), "the object still moves");
        }

        [UnityTest]
        public IEnumerator UnhookedDestroy_LeavesNoDeadKeyInTheIdentityLookup()
        {
            yield return Boot(out _, out _, out GameObject x);
            int before = Manager.IdentityLookupCount;
            Assert.AreEqual(Manager.TrackedCount, before);

            Object.Destroy(x); // raw: the recorder is not told
            yield return null;
            Manager.CaptureTickForTests();

            Assert.AreEqual(before - 1, Manager.IdentityLookupCount, "the dead transform's lookup entry is removed");
            Assert.AreEqual(Manager.TrackedCount, Manager.IdentityLookupCount);
        }
    }
}
