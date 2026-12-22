using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace MoodyBlues.Tests.PlayMode
{
    /// <summary>The capture tick's handling of resync requests and small scales, over a real loopback connection.</summary>
    [TestFixture]
    public sealed class CaptureTickConnectionPlayTests : SessionFixture
    {
        private LoopbackServer _server;
        private MoodyBluesStreamer _connected;

        [TearDown]
        public void StopServer()
        {
            _connected?.Dispose();
            _server?.Dispose();
        }

        private static IEnumerator WaitFor(Func<bool> condition, float seconds = 10f)
        {
            double end = Time.realtimeSinceStartupAsDouble + seconds;
            while (!condition() && Time.realtimeSinceStartupAsDouble < end) yield return null;
            Assert.IsTrue(condition(), "timed out waiting for the condition");
        }

        private IEnumerator Connect()
        {
            var connect = _connected.ConnectAsync();
            yield return WaitFor(() => connect.IsCompleted);
            Assert.IsTrue(connect.Result, "connect failed");
        }

        private GameObject[] BuildScene(int count, Action<GameObject> configure = null)
        {
            GameObject root = Inactive("Root");
            var objects = new GameObject[count];
            for (int i = 0; i < count; i++)
            {
                objects[i] = Child("o" + i, root.transform);
                configure?.Invoke(objects[i]);
            }
            AddManager(root.transform);
            root.SetActive(true);
            return objects;
        }

        private static int SkipTimeStamps(byte[] bytes)
        {
            int at = 0;
            while (at < bytes.Length && bytes[at] == (byte)Serializer.EventType.TimeStamp) at += Serializer.TimeStampSize;
            return at;
        }

        [UnityTest]
        public IEnumerator CaptureTick_WhileOffline_KeepsTheResyncRequest()
        {
            BuildScene(2);
            yield return null;
            Manager.AttachStreamerForTests(Streamer);
            Streamer.RequestResyncForTests();

            Manager.CaptureTickForTests(); // not connected

            Assert.IsTrue(Streamer.ConsumeResyncRequest(), "an offline tick must not swallow the request");
        }

        [UnityTest]
        public IEnumerator CaptureTick_AfterAReconnect_SendsChangedObjectsAbsolute()
        {
            _server = new LoopbackServer();
            _connected = new MoodyBluesStreamer(_server.Uri, "t", 40f);
            yield return Connect();

            GameObject[] objects = BuildScene(3);
            yield return null;
            Manager.AttachStreamerForTests(_connected);
            yield return null;
            Manager.CaptureTickForTests();
            Assert.AreEqual(0, _connected.PeekBufferedForTests().Length, "nothing moved, so a normal tick sends nothing");
            foreach (GameObject o in objects) o.transform.localPosition = new Vector3(1f, 0f, 0f);
            Manager.CaptureTickForTests();
            int before = _connected.PeekBufferedForTests().Length;

            yield return Connect(); // what the reconnect loop does
            Manager.CaptureTickForTests();

            byte[] all = _connected.PeekBufferedForTests();
            var bytes = new byte[all.Length - before];
            Array.Copy(all, before, bytes, 0, bytes.Length);
            Assert.Greater(bytes.Length, Serializer.TimeStampSize);
            int at = SkipTimeStamps(bytes);
            var absolute = new HashSet<byte>
            {
                (byte)Serializer.EventType.TruePosition,
                (byte)Serializer.EventType.TrueTransform, (byte)Serializer.EventType.TruePositionRotationUniformScale,
                (byte)Serializer.EventType.ReparentObject, (byte)Serializer.EventType.DeleteObject,
            };
            Assert.IsTrue(absolute.Contains(bytes[at]), "the resync must be absolute, got event type " + bytes[at]);
            Assert.IsFalse(_connected.ConsumeResyncRequest(), "the request was consumed by the tick");
        }

        [UnityTest]
        public IEnumerator CaptureTick_SmallScaleObject_SendsAbsoluteOnceAndThenNothing()
        {
            GameObject[] objects = BuildScene(1, o => o.transform.localScale = Vector3.one * 0.01f);
            yield return null;
            Manager.AttachStreamerForTests(Streamer);
            yield return null;
            Manager.CaptureTickForTests();
            Streamer.PeekBufferedForTests(); // (the driver ticked too; drain nothing, compare lengths below)
            int baseline = Streamer.PeekBufferedForTests().Length;
            Assert.AreEqual(0, baseline, "an unchanged small scale sends nothing");

            objects[0].transform.localScale = Vector3.one * 0.013f;
            Manager.CaptureTickForTests();
            byte[] bytes = Streamer.PeekBufferedForTests();
            Assert.AreEqual((byte)Serializer.EventType.TrueUniformScale, bytes[SkipTimeStamps(bytes)]);

            int length = bytes.Length;
            for (int i = 0; i < 5; i++) Manager.CaptureTickForTests();
            Assert.AreEqual(length, Streamer.PeekBufferedForTests().Length, "a resting small scale must not spam");
        }
    }
}
