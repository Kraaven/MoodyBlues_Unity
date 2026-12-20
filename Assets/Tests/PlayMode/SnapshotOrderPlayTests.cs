using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.PlayMode
{
    /// <summary>
    /// The start snapshot's order, checked against the receiver's rules (SessionReconstructor): a
    /// delete kills every live object whose parent chain reaches it, and nothing changes a dead
    /// object. The simulation below applies the decoded events the same way.
    /// </summary>
    [TestFixture]
    public sealed class SnapshotOrderPlayTests : SessionFixture
    {
        private sealed class Receiver
        {
            public readonly Dictionary<ushort, ushort> Parent = new();
            public readonly HashSet<ushort> Alive = new();

            public void Apply(List<WireEvent> events)
            {
                foreach (WireEvent e in events)
                {
                    if (e.Type == (byte)Serializer.EventType.InstantiateObject)
                    {
                        Alive.Add(e.Id);
                        Parent[e.Id] = e.Parent;
                    }
                    else if (e.Type == (byte)Serializer.EventType.ReparentObject)
                    {
                        if (Alive.Contains(e.Id)) Parent[e.Id] = e.Parent;
                    }
                    else if (e.Type == (byte)Serializer.EventType.DeleteObject)
                    {
                        if (!Alive.Contains(e.Id)) continue;
                        var doomed = new List<ushort> { e.Id };
                        foreach (ushort id in Alive)
                        {
                            if (id != e.Id && HasAncestor(id, e.Id)) doomed.Add(id);
                        }
                        foreach (ushort id in doomed) Alive.Remove(id);
                    }
                }
            }

            private bool HasAncestor(ushort id, ushort ancestor)
            {
                for (int guard = 0; guard < 64 && Parent.TryGetValue(id, out ushort p) && p != 0; guard++)
                {
                    if (p == ancestor) return true;
                    id = p;
                }
                return false;
            }
        }

        // The receiver starts from the scene as exported: every tracked object alive under its load-time parent.
        private Receiver ReceiverFromLoad(params Transform[] loadHierarchyRoots)
        {
            var receiver = new Receiver();
            foreach (Transform root in loadHierarchyRoots) Seed(receiver, root);
            return receiver;
        }

        private void Seed(Receiver receiver, Transform t)
        {
            if (Manager.TryGetIdForTransform(t, out ushort id))
            {
                receiver.Alive.Add(id);
                ushort parent = 0;
                if (t.parent != null) Manager.TryGetIdForTransform(t.parent, out parent);
                receiver.Parent[id] = parent;
            }
            for (int i = 0; i < t.childCount; i++) Seed(receiver, t.GetChild(i));
        }

        private static int IndexOf(List<WireEvent> events, Serializer.EventType type, ushort id) =>
            events.FindIndex(e => e.Type == (byte)type && e.Id == id);

        private IEnumerator Start(GameObject root)
        {
            root.SetActive(true);
            yield return null;
        }

        [UnityTest]
        public IEnumerator DetachedSurvivor_IsReparentedBeforeItsFolderIsDeleted()
        {
            GameObject root = Inactive("Root");
            GameObject folder = Child("Folder", root.transform);
            GameObject kid = Child("Kid", folder.transform);
            AddManager(root.transform);
            yield return Start(root);

            ushort folderId = IdOf(folder.transform), kidId = IdOf(kid.transform);
            Receiver receiver = ReceiverFromLoad(root.transform);

            folder.transform.DetachChildren();
            Object.DestroyImmediate(folder);

            Manager.WriteStartSnapshot(Streamer);
            List<WireEvent> events = Buffered();

            int reparent = IndexOf(events, Serializer.EventType.ReparentObject, kidId);
            int delete = IndexOf(events, Serializer.EventType.DeleteObject, folderId);
            Assert.GreaterOrEqual(reparent, 0, "the survivor must be reparented");
            Assert.Less(reparent, delete, "reparent before delete, or the folder's delete takes the survivor with it");

            receiver.Apply(events);
            Assert.IsTrue(receiver.Alive.Contains(kidId), "the detached survivor must live");
            Assert.IsFalse(receiver.Alive.Contains(folderId));
        }

        [UnityTest]
        public IEnumerator DetachedThenDestroyedChild_IsGone_WhetherOrNotItsFolderSurvives()
        {
            GameObject root = Inactive("Root");
            GameObject folder = Child("Folder", root.transform);
            GameObject kid = Child("Kid", folder.transform);
            GameObject doomedFolder = Child("DoomedFolder", root.transform);
            GameObject doomedKid = Child("DoomedKid", doomedFolder.transform);
            AddManager(root.transform);
            yield return Start(root);

            ushort kidId = IdOf(kid.transform), doomedKidId = IdOf(doomedKid.transform);
            ushort doomedFolderId = IdOf(doomedFolder.transform);
            Receiver receiver = ReceiverFromLoad(root.transform);

            // Folder survives, its child is detached and destroyed: a delete for the child itself.
            kid.transform.SetParent(null);
            Object.DestroyImmediate(kid);

            // Folder destroyed too: the child's death is covered by the folder's delete, no reparent for a dead object.
            doomedKid.transform.SetParent(null);
            Object.DestroyImmediate(doomedKid);
            Object.DestroyImmediate(doomedFolder);

            Manager.WriteStartSnapshot(Streamer);
            List<WireEvent> events = Buffered();

            Assert.AreEqual(1, events.FindAll(e => e.Type == (byte)Serializer.EventType.DeleteObject && e.Id == kidId).Count);
            Assert.AreEqual(1, events.FindAll(e => e.Type == (byte)Serializer.EventType.DeleteObject && e.Id == doomedFolderId).Count);
            Assert.AreEqual(0, events.FindAll(e => e.Type == (byte)Serializer.EventType.DeleteObject && e.Id == doomedKidId).Count, "covered by its ancestor's delete");
            Assert.AreEqual(0, Count(events, Serializer.EventType.ReparentObject), "nothing alive changed parent");

            receiver.Apply(events);
            Assert.IsFalse(receiver.Alive.Contains(kidId));
            Assert.IsFalse(receiver.Alive.Contains(doomedKidId), "a dead object must stay dead even though it was detached first");
            Assert.IsFalse(receiver.Alive.Contains(doomedFolderId));
        }

        [UnityTest]
        public IEnumerator SurvivorMovedUnderASpawn_IsReparentedAfterTheSpawn_AndBeforeTheDelete()
        {
            GameObject root = Inactive("Root");
            GameObject source = Child("Src", root.transform);
            AddRuntimeManager(root.transform, source);
            GameObject folder = Child("Folder", root.transform);
            GameObject kid = Child("Kid", folder.transform);
            AddManager(root.transform);
            yield return Start(root);
            Receiver receiver = ReceiverFromLoad(root.transform);

            GameObject clone = null;
            ObjectEvents.BeginSpawn();
            try { clone = Object.Instantiate(source); }
            finally { ObjectEvents.EndSpawn(source, clone); }
            ushort cloneId = IdOf(clone.transform), kidId = IdOf(kid.transform), folderId = IdOf(folder.transform);

            kid.transform.SetParent(clone.transform);
            Object.DestroyImmediate(folder);
            yield return null; // the tick registers the spawn

            Manager.WriteStartSnapshot(Streamer);
            List<WireEvent> events = Buffered();

            int spawn = IndexOf(events, Serializer.EventType.InstantiateObject, cloneId);
            int reparent = IndexOf(events, Serializer.EventType.ReparentObject, kidId);
            int delete = IndexOf(events, Serializer.EventType.DeleteObject, folderId);
            Assert.Less(spawn, reparent, "the spawn must exist before something is reparented under it");
            Assert.Less(reparent, delete);

            receiver.Apply(events);
            Assert.IsTrue(receiver.Alive.Contains(kidId));
            Assert.AreEqual(cloneId, receiver.Parent[kidId]);
        }

        [UnityTest]
        public IEnumerator NestedDeadFolders_SendOneDelete_AndTheSurvivorsAreReparentedFirst()
        {
            GameObject root = Inactive("Root");
            GameObject outer = Child("Outer", root.transform);
            GameObject inner = Child("Inner", outer.transform);
            GameObject deep = Child("Deep", inner.transform);
            GameObject survivor = Child("Survivor", inner.transform);
            GameObject sibling = Child("Sibling", outer.transform);
            AddManager(root.transform);
            yield return Start(root);

            ushort outerId = IdOf(outer.transform), innerId = IdOf(inner.transform), deepId = IdOf(deep.transform);
            ushort survivorId = IdOf(survivor.transform), siblingId = IdOf(sibling.transform);
            Receiver receiver = ReceiverFromLoad(root.transform);

            survivor.transform.SetParent(null);
            sibling.transform.SetParent(root.transform);
            Object.DestroyImmediate(outer); // Inner and Deep go with it

            Manager.WriteStartSnapshot(Streamer);
            List<WireEvent> events = Buffered();

            Assert.AreEqual(1, Count(events, Serializer.EventType.DeleteObject), "one delete for the topmost dead folder");
            int delete = IndexOf(events, Serializer.EventType.DeleteObject, outerId);
            Assert.Less(IndexOf(events, Serializer.EventType.ReparentObject, survivorId), delete);
            Assert.Less(IndexOf(events, Serializer.EventType.ReparentObject, siblingId), delete);

            receiver.Apply(events);
            Assert.IsTrue(receiver.Alive.Contains(survivorId));
            Assert.IsTrue(receiver.Alive.Contains(siblingId));
            Assert.IsFalse(receiver.Alive.Contains(outerId));
            Assert.IsFalse(receiver.Alive.Contains(innerId));
            Assert.IsFalse(receiver.Alive.Contains(deepId));
        }

        // ---- Spawn baselines -------------------------------------------------------------------

        [UnityTest]
        public IEnumerator SnapshotSpawn_BaselineIsTheDecodedPose_AndOutOfRangeIsCountedAsAHardClamp()
        {
            GameObject root = Inactive("Root");
            GameObject source = Child("Src", root.transform);
            AddRuntimeManager(root.transform, source);
            AddManager(root.transform);
            yield return Start(root);

            GameObject clone = null;
            ObjectEvents.BeginSpawn();
            try { clone = Object.Instantiate(source); }
            finally { ObjectEvents.EndSpawn(source, clone); }
            clone.transform.position = new Vector3(12.3456f, 0.5f, -3.21f);
            ushort id = IdOf(clone.transform);
            yield return null;

            Manager.WriteStartSnapshot(Streamer);
            Assert.IsTrue(Manager.TryGetLastSent(id, out TrackedState state));
            Assert.AreNotEqual(clone.transform.position, state.LastSentPosition, "baseline must be what the receiver decoded, not the true float");
            Assert.Less(Vector3.Distance(clone.transform.position, state.LastSentPosition), 0.05f);
            Assert.AreEqual(0, Manager.EncodeDiagnostics.HardClamps);

            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("outside the configured absolute position/scale range"));
            clone.transform.position = new Vector3(9000f, 0f, 0f);
            Manager.WriteStartSnapshot(Streamer);
            Assert.GreaterOrEqual(Manager.EncodeDiagnostics.HardClamps, 1, "an out-of-range spawn counts as a hard clamp");
            Assert.IsTrue(Manager.TryGetLastSent(id, out state));
            Assert.LessOrEqual(state.LastSentPosition.x, 500.01f, "the baseline is the clamped value the receiver holds");
        }

        [UnityTest]
        public IEnumerator LiveSpawn_BaselineIsTheDecodedPose()
        {
            GameObject root = Inactive("Root");
            GameObject source = Child("Src", root.transform);
            AddRuntimeManager(root.transform, source);
            AddManager(root.transform);
            yield return Start(root);
            Manager.AttachStreamerForTests(Streamer);

            GameObject clone = null;
            ObjectEvents.BeginSpawn();
            try { clone = Object.Instantiate(source, new Vector3(12.3456f, 0.5f, -3.21f), Quaternion.identity); }
            finally { ObjectEvents.EndSpawn(source, clone); }
            ushort id = IdOf(clone.transform);

            Assert.IsTrue(Manager.TryGetLastSent(id, out TrackedState state));
            Assert.AreNotEqual(clone.transform.localPosition, state.LastSentPosition);
            Assert.Less(Vector3.Distance(clone.transform.localPosition, state.LastSentPosition), 0.05f);
        }

        // ---- Reconnect re-send -----------------------------------------------------------------

        [UnityTest]
        public IEnumerator ReconnectResend_RestatesParentsDeletesAndVisibility_ReparentsBeforeDeletes()
        {
            GameObject root = Inactive("Root");
            GameObject source = Child("Src", root.transform);
            AddRuntimeManager(root.transform, source);
            GameObject folder = Child("Folder", root.transform);
            GameObject kid = Child("Kid", folder.transform);
            GameObject hidden = Child("Hidden", root.transform);
            AddManager(root.transform);
            yield return Start(root);
            Manager.AttachStreamerForTests(Streamer);

            ushort kidId = IdOf(kid.transform), folderId = IdOf(folder.transform), hiddenId = IdOf(hidden.transform);

            GameObject clone = null;
            ObjectEvents.BeginSpawn();
            try { clone = Object.Instantiate(source); }
            finally { ObjectEvents.EndSpawn(source, clone); }
            ushort cloneId = IdOf(clone.transform);

            kid.transform.SetParent(clone.transform);
            ObjectEvents.ParentChanged(kid.transform);
            hidden.SetActive(false);
            ObjectEvents.ActiveChanged(hidden);
            ObjectEvents.Destroying(folder);
            Object.DestroyImmediate(folder);

            // Pretend the first send was lost: start with an empty buffer, then re-send.
            var fresh = new MoodyBluesStreamer(new System.Uri("ws://localhost:1/stream"), "t", 40f);
            Manager.ResendSessionStateForTests(fresh);
            Streamer.Dispose();
            Streamer = fresh;
            List<WireEvent> events = Buffered();

            Assert.AreEqual((byte)Serializer.EventType.TimeStamp, events[0].Type, "a timestamp comes first");
            int spawn = IndexOf(events, Serializer.EventType.InstantiateObject, cloneId);
            int reparent = IndexOf(events, Serializer.EventType.ReparentObject, kidId);
            int delete = IndexOf(events, Serializer.EventType.DeleteObject, folderId);
            Assert.GreaterOrEqual(spawn, 0, "live spawns are repeated (the receiver ignores a known one)");
            Assert.Less(spawn, reparent);
            Assert.Less(reparent, delete);
            Assert.GreaterOrEqual(IndexOf(events, Serializer.EventType.HideObject, hiddenId), 0, "visibility is restated");
            Assert.GreaterOrEqual(IndexOf(events, Serializer.EventType.ShowObject, cloneId), 0, "every spawn gets explicit visibility");
        }
    }
}
