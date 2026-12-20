using System.Collections;
using System.Collections.Generic;
using MoodyBlues.Tests.HookedGame;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace MoodyBlues.Tests.PlayMode
{
    /// <summary>
    /// Plain Unity calls made by a rewritten game assembly (HookedGame) reach the real recorder as
    /// the right wire events. The recorder and the hooks are each tested alone elsewhere; these
    /// prove the two are joined.
    /// </summary>
    [TestFixture]
    public sealed class HookedGamePlayTests : SessionFixture
    {
        private readonly List<AuditEntry> _audit = new();
        private GameObject _root;
        private GameObject _source;
        private GameObject _victim;
        private GameObject _holder;
        private PrefabTemplate _template;

        [TearDown]
        public void Unsubscribe()
        {
            MoodyBluesAudit.Reported -= _audit.Add;
            SpawnsWhenAwake.Armed = false;
            SpawnsWhenAwake.Child = null;
        }

        /// <summary>A scene with a library prefab (one child), a victim, a holder, a manager and, unless <paramref name="recording"/> is false, a streamer. <paramref name="extraPrefabs"/> builds more library prefabs under the root.</summary>
        private IEnumerator Boot(bool recording, System.Func<Transform, GameObject[]> extraPrefabs = null)
        {
            _root = Inactive("Root");
            _source = Child("Src", _root.transform);
            Child("Kid", _source.transform);
            _victim = Child("Victim", _root.transform);
            _holder = Child("Holder", _root.transform, new Vector3(1f, 0f, 0f));
            var prefabs = new List<GameObject> { _source };
            if (extraPrefabs != null) prefabs.AddRange(extraPrefabs(_root.transform));
            AddRuntimeManager(_root.transform, prefabs.ToArray());
            AddManager(_root.transform);
            _root.SetActive(true);
            yield return null;
            if (recording) Manager.AttachStreamerForTests(Streamer);
            Assert.IsTrue(Manager.TryGetTemplate(_source, out _template));

            _audit.Clear();
            MoodyBluesAudit.Enabled = true;
            MoodyBluesAudit.Reported += _audit.Add;
        }

        private List<WireEvent> Of(Serializer.EventType type) => Buffered().FindAll(e => e.Type == (byte)type);

        private int CountOf(Serializer.EventType type) => Count(Buffered(), type);

        [UnityTest]
        public IEnumerator Instantiate_WithPositionRotationParent_IsOneInstantiateObjectWithTheRightFields()
        {
            yield return Boot(true);
            Quaternion rotation = Quaternion.Euler(0f, 90f, 0f);

            GameObject clone = GameCalls.Spawn(_source, new Vector3(4f, 5f, 6f), rotation, _holder.transform);

            List<WireEvent> spawns = Of(Serializer.EventType.InstantiateObject);
            Assert.AreEqual(1, spawns.Count, "one InstantiateObject, no duplicates");
            ushort id = IdOf(clone.transform);
            Assert.AreEqual(id, spawns[0].Id);
            Assert.AreEqual(_template.RootId, spawns[0].Template);
            Assert.AreEqual(IdOf(_holder.transform), spawns[0].Parent);
            Assert.AreEqual((ushort)(id + 1), IdOf(clone.transform.GetChild(0)), "the whole clone is one block of IDs");
            Assert.Less(Vector3.Distance(new Vector3(4f, 5f, 6f), clone.transform.position), 0.001f);

            var expected = new byte[Serializer.InstantiateObjectSize];
            Transform t = clone.transform;
            Serializer.SerializeInstantiateObject(id, _template.RootId, spawns[0].Parent, t.localPosition, t.localRotation, t.localScale, expected);
            CollectionAssert.AreEqual(expected, spawns[0].Raw, "the event carries the clone's local transform");
        }

        [UnityTest]
        public IEnumerator Instantiate_OfAPrefabOutsideTheLibrary_RecordsNothingAndAuditsAnError()
        {
            yield return Boot(true);
            var ball = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Samples/Prefabs/Ball.prefab");
            Assert.IsNotNull(ball);

            GameObject clone = GameCalls.Spawn(ball);

            Assert.IsNotNull(clone);
            Assert.IsFalse(Manager.TryGetIdForTransform(clone.transform, out _));
            Assert.AreEqual(0, CountOf(Serializer.EventType.InstantiateObject));
            Assert.AreEqual(1, _audit.FindAll(a => a.Category == AuditCategory.Created && a.Severity == AuditSeverity.Error && a.Message.Contains("prefab library")).Count);
        }

        [UnityTest]
        public IEnumerator DestroyGameObject_EmitsOneDeleteObjectNow_AndTheSweepAddsNone()
        {
            yield return Boot(true);
            ushort id = IdOf(_victim.transform);

            GameCalls.Destroy(_victim);

            Assert.IsTrue(_victim != null, "Unity keeps the object until the end of the frame");
            List<WireEvent> deletes = Of(Serializer.EventType.DeleteObject);
            Assert.AreEqual(1, deletes.Count);
            Assert.AreEqual(id, deletes[0].Id);

            yield return null;
            Manager.CaptureTickForTests();
            Assert.IsTrue(_victim == null);
            Assert.AreEqual(1, CountOf(Serializer.EventType.DeleteObject), "the sweep must not delete it a second time");
            Assert.IsFalse(_audit.Exists(a => a.Category == AuditCategory.Destroyed && a.Severity == AuditSeverity.Warning));
        }

        [UnityTest]
        public IEnumerator DestroyWithDelay_EmitsExactlyOneDeleteObject_OnlyOnceItHasDied()
        {
            yield return Boot(true);
            ushort id = IdOf(_victim.transform);

            GameCalls.Destroy(_victim, 0.05f);
            Assert.AreEqual(0, CountOf(Serializer.EventType.DeleteObject), "nothing while it is alive");
            Manager.CaptureTickForTests();
            Assert.AreEqual(0, CountOf(Serializer.EventType.DeleteObject));

            yield return new WaitForSeconds(0.3f);
            Assert.IsTrue(_victim == null);
            Manager.CaptureTickForTests();

            List<WireEvent> deletes = Of(Serializer.EventType.DeleteObject);
            Assert.AreEqual(1, deletes.Count);
            Assert.AreEqual(id, deletes[0].Id);
            Manager.CaptureTickForTests();
            Assert.AreEqual(1, CountOf(Serializer.EventType.DeleteObject));
            Assert.IsFalse(_audit.Exists(a => a.Category == AuditCategory.Destroyed && a.Severity == AuditSeverity.Warning), "a scheduled destroy is expected");
        }

        [UnityTest]
        public IEnumerator DestroyComponent_EmitsNoEvent()
        {
            yield return Boot(true);
            var mover = _victim.AddComponent<TestMover>();

            GameCalls.Destroy(mover);
            yield return null;
            Manager.CaptureTickForTests();

            Assert.IsTrue(mover == null);
            Assert.IsTrue(_victim != null);
            Assert.AreEqual(0, CountOf(Serializer.EventType.DeleteObject));
            Assert.IsFalse(_audit.Exists(a => a.Category == AuditCategory.Destroyed));
        }

        [UnityTest]
        public IEnumerator SetActive_EmitsHideThenShow_AndNothingForTheSameValue()
        {
            yield return Boot(true);
            ushort id = IdOf(_victim.transform);

            GameCalls.SetActive(_victim, true);
            Assert.AreEqual(0, Buffered().FindAll(e => e.Type == (byte)Serializer.EventType.HideObject || e.Type == (byte)Serializer.EventType.ShowObject).Count, "already active");

            GameCalls.SetActive(_victim, false);
            Assert.AreEqual(1, CountOf(Serializer.EventType.HideObject));
            Assert.AreEqual(id, Of(Serializer.EventType.HideObject)[0].Id);
            Assert.AreEqual(0, CountOf(Serializer.EventType.ShowObject));

            GameCalls.SetActive(_victim, false);
            Assert.AreEqual(1, CountOf(Serializer.EventType.HideObject), "already inactive");

            GameCalls.SetActive(_victim, true);
            Assert.AreEqual(1, CountOf(Serializer.EventType.HideObject));
            Assert.AreEqual(1, CountOf(Serializer.EventType.ShowObject));
            Assert.AreEqual(id, Of(Serializer.EventType.ShowObject)[0].Id);
        }

        [UnityTest]
        public IEnumerator SetParentAndParentProperty_EmitOneReparentEach()
        {
            yield return Boot(true);
            ushort victimId = IdOf(_victim.transform);
            ushort holderId = IdOf(_holder.transform);

            GameCalls.SetParent(_victim.transform, _holder.transform);
            List<WireEvent> reparents = Of(Serializer.EventType.ReparentObject);
            Assert.AreEqual(1, reparents.Count);
            Assert.AreEqual(victimId, reparents[0].Id);
            Assert.AreEqual(holderId, reparents[0].Parent);

            GameCalls.SetParentProperty(_victim.transform, null);
            reparents = Of(Serializer.EventType.ReparentObject);
            Assert.AreEqual(2, reparents.Count, "one more for parent =");
            Assert.AreEqual(victimId, reparents[1].Id);
            Assert.AreEqual(0, reparents[1].Parent, "0 is the scene root");
        }

        [UnityTest]
        public IEnumerator PrefabThatSpawnsAnotherInAwake_RegistersOuterBeforeInner_BothOnce()
        {
            GameObject outerSource = null;
            GameObject innerSource = null;
            yield return Boot(true, root =>
            {
                outerSource = Child("Outer", root);
                Child("OuterKid", outerSource.transform);
                outerSource.AddComponent<SpawnsWhenAwake>();
                innerSource = Child("Inner", root);
                return new[] { outerSource, innerSource };
            });
            Assert.IsTrue(Manager.TryGetTemplate(innerSource, out PrefabTemplate innerTemplate));
            Assert.IsTrue(Manager.TryGetTemplate(outerSource, out PrefabTemplate outerTemplate));

            SpawnsWhenAwake.Child = innerSource;
            SpawnsWhenAwake.Armed = true;
            GameObject outer;
            try { outer = GameCalls.Spawn(outerSource); }
            finally { SpawnsWhenAwake.Armed = false; }

            ushort outerId = IdOf(outer.transform);
            List<WireEvent> spawns = Of(Serializer.EventType.InstantiateObject);
            Assert.AreEqual(2, spawns.Count, "each spawn once");
            Assert.AreEqual(outerId, spawns[0].Id, "outer registered first");
            Assert.AreEqual(outerTemplate.RootId, spawns[0].Template);
            Assert.AreEqual((ushort)(outerId + 2), spawns[1].Id, "inner after the outer's block");
            Assert.AreEqual(innerTemplate.RootId, spawns[1].Template);
            Assert.AreEqual(0, spawns[1].Parent, "inner was spawned at the root");
            Assert.AreEqual(0, _audit.FindAll(a => a.Severity != AuditSeverity.Info).Count);
        }

        [UnityTest]
        public IEnumerator MethodGroupDelegate_RecordsTheCall()
        {
            yield return Boot(true);
            ushort id = IdOf(_victim.transform);

            System.Action<bool> setter = GameCalls.ActiveSetter(_victim);
            setter(false);

            Assert.AreEqual(1, CountOf(Serializer.EventType.HideObject));
            Assert.AreEqual(id, Of(Serializer.EventType.HideObject)[0].Id);
            setter(true);
            Assert.AreEqual(1, CountOf(Serializer.EventType.ShowObject));
        }

        [UnityTest]
        public IEnumerator SpawnThenDestroyInTheSameFrame_IsOneInstantiateThenOneDelete()
        {
            yield return Boot(true);

            GameObject clone = GameCalls.SpawnAndDestroy(_source);

            Assert.IsTrue(clone != null, "alive until the end of the frame");
            List<WireEvent> all = Buffered();
            int spawn = all.FindIndex(e => e.Type == (byte)Serializer.EventType.InstantiateObject);
            int delete = all.FindIndex(e => e.Type == (byte)Serializer.EventType.DeleteObject);
            Assert.AreEqual(1, Count(all, Serializer.EventType.InstantiateObject));
            Assert.AreEqual(1, Count(all, Serializer.EventType.DeleteObject));
            Assert.Less(spawn, delete, "the spawn comes first");
            Assert.AreEqual(all[spawn].Id, all[delete].Id);

            yield return null;
            Manager.CaptureTickForTests();
            Assert.AreEqual(1, CountOf(Serializer.EventType.InstantiateObject));
            Assert.AreEqual(1, CountOf(Serializer.EventType.DeleteObject), "the sweep adds nothing");
            Assert.IsFalse(Manager.TryGetTransform(all[spawn].Id, out _));
        }

        [UnityTest]
        public IEnumerator SpawnBeforeRecordingStarts_AppearsInTheStartSnapshotOnce()
        {
            yield return Boot(false);

            GameObject clone = GameCalls.Spawn(_source);
            ushort id = IdOf(clone.transform);
            Assert.AreEqual(0, Streamer.PeekBufferedForTests().Length, "nothing is sent before recording");

            Manager.WriteStartSnapshot(Streamer);

            List<WireEvent> spawns = Of(Serializer.EventType.InstantiateObject);
            Assert.AreEqual(1, spawns.Count);
            Assert.AreEqual(id, spawns[0].Id);
            Assert.AreEqual(_template.RootId, spawns[0].Template);
        }
    }
}
