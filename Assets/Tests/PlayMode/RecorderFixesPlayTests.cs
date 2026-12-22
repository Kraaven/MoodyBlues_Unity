using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.PlayMode
{
    /// <summary>Resync, reactivation and snapshot leave unchanged values alone; scenes and second recorders.</summary>
    [TestFixture]
    public sealed class RecorderFixesPlayTests : SessionFixture
    {
        private LoopbackServer _server;
        private MoodyBluesStreamer _connected;
        private readonly List<Scene> _extraScenes = new();

        [UnityTearDown]
        public IEnumerator CleanUp()
        {
            MoodyBluesSessionManager.WebGlForTests = null;
            _connected?.Dispose();
            _server?.Dispose();
            foreach (Scene scene in _extraScenes)
            {
                if (!scene.isLoaded) continue;
                SceneManager.SetActiveScene(TestScene);
                yield return SceneManager.UnloadSceneAsync(scene);
            }
            _extraScenes.Clear();
        }

        private static IEnumerator Connect(MoodyBluesStreamer streamer)
        {
            var connect = streamer.ConnectAsync();
            double end = Time.realtimeSinceStartupAsDouble + 10;
            while (!connect.IsCompleted && Time.realtimeSinceStartupAsDouble < end) yield return null;
            Assert.IsTrue(connect.IsCompleted && connect.Result, "connect failed");
        }

        private static List<WireEvent> Since(MoodyBluesStreamer streamer, int length)
        {
            byte[] all = streamer.PeekBufferedForTests();
            var rest = new byte[all.Length - length];
            Array.Copy(all, length, rest, 0, rest.Length);
            return Decode(rest);
        }

        private Scene NewScene()
        {
            Scene scene = SceneManager.CreateScene("MBTest_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            _extraScenes.Add(scene);
            return scene;
        }

        private static readonly Vector3 Big = new Vector3(14f, 1f, 14f); // past the default scaleMax of 10

        [UnityTest]
        public IEnumerator Resync_SendsOnlyWhatChanged_IncludingWhatCameBack()
        {
            _server = new LoopbackServer();
            _connected = new MoodyBluesStreamer(_server.Uri, "t", 40f);
            yield return Connect(_connected);

            GameObject root = Inactive("Root");
            GameObject ground = Child("Ground", root.transform);
            ground.transform.localScale = Big;
            GameObject turned = Child("Turned", root.transform);
            turned.transform.localScale = Big;
            GameObject returner = Child("Returner", root.transform);
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;
            Manager.AttachStreamerForTests(_connected);

            turned.transform.localRotation = Quaternion.Euler(0f, 45f, 0f);
            returner.transform.localPosition = new Vector3(1f, 0f, 0f);
            Manager.CaptureTickForTests();
            returner.transform.localPosition = Vector3.zero;
            Manager.CaptureTickForTests();

            // Measured before reconnecting: the tick driver may run the resync while this waits.
            int length = _connected.PeekBufferedForTests().Length;
            yield return Connect(_connected); // what the reconnect loop does
            Manager.CaptureTickForTests();
            List<WireEvent> events = Since(_connected, length);

            Assert.IsFalse(events.Exists(e => e.IsTransform && e.Id == IdOf(ground.transform)), "an untouched object must not be re-sent");
            Assert.AreEqual((byte)Serializer.EventType.TruePosition, events.Find(e => e.IsTransform && e.Id == IdOf(returner.transform)).Type);
            byte turnedType = events.Find(e => e.IsTransform && e.Id == IdOf(turned.transform)).Type;
            Assert.IsTrue(turnedType == (byte)Serializer.EventType.TrueRotation || turnedType == (byte)Serializer.EventType.TrueRotationSingleAxis,
                "only the rotation, or the scale would be clamped; got " + turnedType);
            Assert.AreEqual(0, Manager.EncodeDiagnostics.HardClamps);
        }

        [UnityTest]
        public IEnumerator SnapshotAndReactivation_DoNotSendUnchangedScale()
        {
            GameObject root = Inactive("Root");
            GameObject ground = Child("Ground", root.transform);
            ground.transform.localScale = Big;
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;

            ground.transform.localPosition = new Vector3(2f, 0f, 0f);
            Manager.WriteStartSnapshot(Streamer);
            Assert.AreEqual((byte)Serializer.EventType.TruePosition, Buffered().Find(e => e.IsTransform).Type);

            Manager.AttachStreamerForTests(Streamer);
            int length = Streamer.PeekBufferedForTests().Length;
            ground.SetActive(false);
            ObjectEvents.ActiveChanged(ground);
            ground.transform.localPosition = new Vector3(5f, 0f, 0f);
            ground.SetActive(true);
            ObjectEvents.ActiveChanged(ground);

            List<WireEvent> events = Since(Streamer, length);
            Assert.AreEqual((byte)Serializer.EventType.TruePosition, events.Find(e => e.IsTransform).Type);
            Assert.AreEqual(0, Manager.EncodeDiagnostics.HardClamps);
        }

        [UnityTest]
        public IEnumerator Recorder_WalksItsOwnScene_NotTheActiveOne()
        {
            Scene other = NewScene();
            SceneManager.SetActiveScene(other);
            new GameObject("Elsewhere");
            SceneManager.SetActiveScene(TestScene);
            GameObject root = Inactive("Root");
            GameObject mine = Child("Mine", root.transform);
            AddManager(root.transform);
            SceneManager.SetActiveScene(other);

            string expected = WalkHash(null, out _);
            root.SetActive(true);
            yield return null;

            Assert.AreEqual(expected, Manager.StructuralHash);
            Assert.AreEqual(2, IdOf(mine.transform));
        }

        [UnityTest]
        public IEnumerator SceneId_ComesFromTheBakedHolderOfThatScene()
        {
            Scene other = NewScene();
            Bake(other, "other-id");
            Bake(TestScene, "test-id");
            SceneIdentity.OverrideForTests = null;
            yield return null;

            Assert.AreEqual("test-id", SceneIdentity.GetSceneId(TestScene));
            Assert.AreEqual("other-id", SceneIdentity.GetSceneId(other));
        }

        private static void Bake(Scene scene, string id)
        {
            var holder = new GameObject(BakedSceneId.HolderName);
            SceneManager.MoveGameObjectToScene(holder, scene);
            holder.AddComponent<BakedSceneId>().SetSceneId(id);
        }

        private MoodyBluesSessionManager AddSecond(out Scene scene)
        {
            MoodyBluesSessionManager first = Manager;
            scene = NewScene();
            GameObject root = Inactive("Second");
            SceneManager.MoveGameObjectToScene(root, scene);
            MoodyBluesSessionManager second = AddManager(root.transform);
            root.SetActive(true);
            Manager = first;
            return second;
        }

        private IEnumerator StartFirst()
        {
            GameObject root = Inactive("Root");
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;
        }

        [UnityTest]
        public IEnumerator SecondRecorder_Waits_AndTakesOverWhenTheFirstIsDestroyed()
        {
            yield return StartFirst();
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("is already recording"));
            MoodyBluesSessionManager second = AddSecond(out _);
            yield return null;

            Assert.AreSame(Manager, MoodyBluesSessionManager.Instance);
            bool? started = null;
            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("another recorder is active"));
            second.StartRecording(ok => started = ok);
            Assert.AreEqual(false, started);

            Object.Destroy(Manager.gameObject);
            yield return null;
            Assert.AreSame(second, MoodyBluesSessionManager.Instance);
        }

        [UnityTest]
        public IEnumerator SceneChange_NewAwakeBeforeOldDestroy_NewRecorderRecords()
        {
            yield return StartFirst();
            bool warned = false;
            Application.LogCallback watch = (message, _, _) => warned |= message.Contains("is already recording");
            Application.logMessageReceived += watch;
            MoodyBluesSessionManager second = AddSecond(out _);
            Object.DestroyImmediate(Manager.gameObject); // before the second's Start: no warning
            yield return null;
            Application.logMessageReceived -= watch;

            Assert.AreSame(second, MoodyBluesSessionManager.Instance);
            second.AttachStreamerForTests(Streamer);
            second.WriteStartSnapshot(Streamer);
            Assert.Greater(Streamer.PeekBufferedForTests().Length, 0);
            Assert.IsFalse(warned, "a scene change must not warn about a second recorder");
        }

        [UnityTest]
        public IEnumerator WebGl_RecorderIsInert_WithOneLine()
        {
            MoodyBluesSessionManager.WebGlForTests = true;
            LogAssert.Expect(LogType.Warning, "MoodyBlues: WebGL builds cannot record, so nothing is recorded.");
            yield return StartFirst();

            Assert.IsNull(Manager.GetComponent("MoodyBluesTickDriver"));
            Assert.IsFalse(Manager.IsRecording);
            Assert.IsNull(Manager.StructuralHash);
            LogAssert.NoUnexpectedReceived();
        }

        [UnityTest]
        public IEnumerator ScreenSpaceCanvas_OutOfRangeIsNotAnError_WorldSpaceStillIs()
        {
            GameObject root = Inactive("Root");
            var screen = new GameObject("Screen", typeof(Canvas));
            screen.transform.SetParent(root.transform, false);
            screen.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
            var button = new GameObject("Button", typeof(RectTransform));
            button.transform.SetParent(screen.transform, false);
            var world = new GameObject("World", typeof(Canvas));
            world.transform.SetParent(root.transform, false);
            world.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            AddManager(root.transform);
            root.SetActive(true);
            yield return null;

            button.transform.localPosition = new Vector3(900f, 0f, 0f);
            Manager.WriteStartSnapshot(Streamer);
            Assert.AreEqual(0, Manager.EncodeDiagnostics.HardClamps);

            world.transform.localPosition = new Vector3(900f, 0f, 0f);
            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("outside the configured absolute"));
            Manager.WriteStartSnapshot(Streamer);
        }
    }
}
