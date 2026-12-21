using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.PlayMode
{
    /// <summary>
    /// The scene's IDs and hash are taken in the session manager's Awake, before any game script, so
    /// they equal what the editor export computes from the saved scene; what scripts do afterwards
    /// reaches the receiver as ordinary events in the start snapshot.
    /// </summary>
    [TestFixture]
    public sealed class SceneIdentityPlayTests : SessionFixture
    {
        // Builds Root(inactive) { Mover-host "Obj" (first), Manager }, so the script is earlier in the hierarchy than the manager.
        private GameObject BuildMoverScene(bool inAwake, out GameObject obj)
        {
            GameObject root = Inactive("Root");
            obj = Child("Obj", root.transform, new Vector3(1f, 2f, 3f));
            var mover = obj.AddComponent<TestMover>();
            mover.InAwake = inAwake;
            AddManager(root.transform);
            return root;
        }

        private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance = 0.05f) =>
            Assert.Less(Vector3.Distance(expected, actual), tolerance, $"expected {expected}, got {actual}");

        [UnityTest]
        public IEnumerator PositionRandomisedInAwake_HashMatchesSavedScene_AndSnapshotCarriesTheMove()
        {
            GameObject root = BuildMoverScene(true, out GameObject obj);
            string expected = WalkHash(null, out _);

            root.SetActive(true);
            yield return null;

            Assert.AreEqual(expected, Manager.StructuralHash, "hash must describe the scene as saved, not as Awake left it");
            Assert.AreEqual(new Vector3(7.5f, 1.25f, -3f), obj.transform.position, "the script did run");

            Manager.WriteStartSnapshot(Streamer);
            List<WireEvent> events = Buffered();
            WireEvent move = events.Find(e => e.IsTransform && e.Id == IdOf(obj.transform));
            Assert.AreNotEqual(0, move.Type, "snapshot must contain the move");
            AssertNear(new Vector3(7.5f, 1.25f, -3f), move.Position);
        }

        [UnityTest]
        public IEnumerator PositionRandomisedInStart_HashMatchesSavedScene_AndSnapshotCarriesTheMove()
        {
            GameObject root = BuildMoverScene(false, out GameObject obj);
            string expected = WalkHash(null, out _);

            root.SetActive(true);
            yield return null;

            Assert.AreEqual(expected, Manager.StructuralHash);

            Manager.WriteStartSnapshot(Streamer);
            WireEvent move = Buffered().Find(e => e.IsTransform && e.Id == IdOf(obj.transform));
            Assert.AreNotEqual(0, move.Type);
            AssertNear(new Vector3(7.5f, 1.25f, -3f), move.Position);
        }

        [UnityTest]
        public IEnumerator SpawnInAwake_HashUnchanged_AndSnapshotInstantiatesIt()
        {
            GameObject root = Inactive("Root");
            GameObject source = Child("Src", root.transform);
            Child("Kid", source.transform, new Vector3(0f, 1f, 0f));
            MoodyBluesRuntimeManager runtime = AddRuntimeManager(root.transform, source);
            Child("SpawnerHost", root.transform).AddComponent<TestSpawner>().Prefab = source;
            AddManager(root.transform);

            string expected = WalkHash(runtime, out int walkCount);

            root.SetActive(true);
            yield return null;

            Assert.AreEqual(expected, Manager.StructuralHash);

            Assert.IsTrue(Manager.TryGetTemplate(source, out PrefabTemplate template));
            Assert.IsTrue(Manager.IsVirtualTemplateId(template.RootId));
            Assert.IsFalse(Manager.TryGetTransform(template.RootId, out _), "templates are virtual: no object behind the ID");

            Manager.WriteStartSnapshot(Streamer);
            List<WireEvent> events = Buffered();

            WireEvent spawn = events.Find(e => e.Type == (byte)Serializer.EventType.InstantiateObject);
            Assert.AreEqual((ushort)(walkCount + 1), spawn.Id, "the spawn takes the next ID after the walk");
            Assert.AreEqual(template.RootId, spawn.Template);
            Assert.IsTrue(Manager.IsSpawnPart((ushort)(spawn.Id + 1)), "the spawned child is registered in the same block");
            Assert.AreEqual(0, Count(events, Serializer.EventType.DeleteObject), "virtual template IDs must not look destroyed");
        }

        [UnityTest]
        public IEnumerator DestroyInAwake_HashUnchanged_AndSnapshotDeletesTopmostOnly()
        {
            GameObject root = Inactive("Root");
            GameObject victim = Child("Victim", root.transform);
            Child("VictimKid", victim.transform);
            Child("DestroyerHost", root.transform).AddComponent<TestDestroyer>().Victim = victim;
            AddManager(root.transform);

            string expected = WalkHash(null, out _);
            Transform victimTransform = victim.transform;

            root.SetActive(true);
            yield return null;

            Assert.AreEqual(expected, Manager.StructuralHash);
            Assert.IsTrue(victim == null);

            Manager.WriteStartSnapshot(Streamer);
            List<WireEvent> events = Buffered();
            Assert.AreEqual(1, Count(events, Serializer.EventType.DeleteObject), "only the topmost destroyed object is sent");
            Assert.AreEqual(1, events.FindAll(e => e.Type == (byte)Serializer.EventType.DeleteObject && e.Id == 2).Count, "Victim is ObjectID 2");
        }

        [UnityTest]
        public IEnumerator LibraryHash_RuntimeVirtualEqualsEditorRealForm()
        {
            GameObject root = Inactive("Root");
            GameObject source = Child("Src", root.transform, new Vector3(4f, 5f, 6f));
            source.transform.localScale = new Vector3(2f, 2f, 2f);
            Child("Kid", source.transform);
            GameObject editorOnly = Child("EditorStuff", source.transform);
            editorOnly.tag = "EditorOnly";
            Child("LateKid", source.transform);
            MoodyBluesRuntimeManager runtime = AddRuntimeManager(root.transform, source);
            Child("Later", root.transform);
            AddManager(root.transform);

            // The editor export's form: real templates, plain walk.
            GameObject library = MoodyBluesRuntimeManager.BuildTemplateLibrary(runtime.transform, runtime.Prefabs);
            string real = WalkHash(null, out int realCount);
            Object.DestroyImmediate(library);
            string virtualForm = WalkHash(runtime, out int virtualCount);

            root.SetActive(true);
            yield return null;

            Assert.AreEqual(realCount, virtualCount);
            Assert.AreEqual(real, virtualForm);
            Assert.AreEqual(real, Manager.StructuralHash, "the running game must hash like the editor export");
        }

        [UnityTest]
        public IEnumerator ScreenSpaceCanvasWithScaler_HashMatchesTheWalkAfterTheScalerApplied()
        {
            GameObject root = Inactive("Root");
            GameObject cube = Child("Cube", root.transform, new Vector3(1f, 2f, 3f));
            var canvasGo = new GameObject("Canvas", typeof(Canvas), typeof(CanvasScaler));
            canvasGo.transform.SetParent(root.transform, false);
            canvasGo.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
            CanvasScaler scaler = canvasGo.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(123f, 456f); // unlike any screen, so scaling must change the pose
            var button = new GameObject("Button", typeof(RectTransform));
            button.transform.SetParent(canvasGo.transform, false);
            AddManager(root.transform);

            string saved = WalkHash(null, out _);
            Vector3 poseBefore = canvasGo.transform.localScale;
            Vector2 sizeBefore = canvasGo.GetComponent<RectTransform>().sizeDelta;

            root.SetActive(true);
            yield return null;
            yield return null;
            yield return null;

            bool moved = canvasGo.transform.localScale != poseBefore || canvasGo.GetComponent<RectTransform>().sizeDelta != sizeBefore;
            Assert.IsTrue(moved, "the canvas pose must have changed after the scaler ran, otherwise this test proves nothing");

            string after = WalkHash(null, out _);
            Assert.AreEqual(after, Manager.StructuralHash, "UI layout must not influence the hash");
            Assert.AreEqual(saved, Manager.StructuralHash);
            Assert.IsNotNull(cube);
        }

        [UnityTest]
        public IEnumerator LateUpdateChangesByOrdinaryScripts_AreSampledTheSameFrame()
        {
            GameObject root = Inactive("Root");
            GameObject obj = Child("Late", root.transform);
            obj.AddComponent<TestLateMover>();
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;

            Manager.AttachStreamerForTests(Streamer);

            float lastBaseline = float.NaN;
            int checkedTicks = 0;
            ushort id = IdOf(obj.transform);

            // Runs after every other LateUpdate of the frame, the capture tick's included.
            var probe = Child("Probe", root.transform).AddComponent<TestLastLateUpdate>();
            probe.Callback = () =>
            {
                Assert.IsTrue(Manager.TryGetLastSent(id, out TrackedState state));
                float baseline = state.LastSentPosition.x;
                if (baseline == lastBaseline) return;

                // A tick ran this frame: it must have seen this frame's LateUpdate, not last frame's.
                if (!float.IsNaN(lastBaseline))
                {
                    Assert.AreEqual(Time.frameCount % 100, baseline, 0.2f, "the tick ran before another script's LateUpdate");
                    checkedTicks++;
                }
                lastBaseline = baseline;
            };

            for (int frame = 0; frame < 300 && checkedTicks < 3; frame++) yield return null;

            Assert.GreaterOrEqual(checkedTicks, 3, "no capture ticks observed");
        }
    }
}
