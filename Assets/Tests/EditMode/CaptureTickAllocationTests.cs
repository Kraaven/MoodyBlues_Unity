using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools.Constraints;
using Is = UnityEngine.TestTools.Constraints.Is;

namespace MoodyBlues.Tests
{
    /// <summary>
    /// The capture tick runs every frame at the capture rate for the whole session, so any managed
    /// allocation in it becomes steady GC pressure proportional to the tracked object count. This
    /// pins it at zero for a large, fully moving scene with no socket attached (events buffer and
    /// the send pump early-outs).
    /// </summary>
    [TestFixture]
    public sealed class CaptureTickAllocationTests
    {
        private const int ObjectCount = 2000;

        private GameObject _host;
        private readonly List<Transform> _objects = new List<Transform>(ObjectCount);

        [SetUp]
        public void SetUp()
        {
            Serializer.ConfigureRanges(
                positionRange: 500f,
                scaleMin: -1f,
                scaleMax: 10f,
                deltaPositionRange: 1.5f,
                deltaRotationComponentRange: 0.25f,
                deltaSingleAxisAngleRange: 2f,
                deltaScaleRange: 1f);

            _host = new GameObject("CaptureTickAllocationTests");
            for (int i = 0; i < ObjectCount; i++)
            {
                var child = new GameObject("o" + i).transform;
                child.SetParent(_host.transform, false);
                _objects.Add(child);
            }
        }

        [TearDown]
        public void TearDown()
        {
            _objects.Clear();
            if (_host != null) UnityEngine.Object.DestroyImmediate(_host);
        }

        private void MoveAll(float offset)
        {
            for (int i = 0; i < _objects.Count; i++)
            {
                _objects[i].localPosition = new Vector3(offset, i * 0.001f, 0f);
                _objects[i].localRotation = Quaternion.Euler(0f, offset * 10f, 0f);
            }
        }

        [Test]
        public void CaptureTick_WithManyMovingObjects_AllocatesNoGcMemory()
        {
            var manager = _host.AddComponent<MoodyBluesSessionManager>();
            var streamer = new MoodyBluesStreamer(new Uri("ws://localhost:1/stream"), "token", 40f);
            manager.InitializeCaptureSetForTests(streamer, _objects);

            // Warm up with a few moving ticks: Burst compilation, first-use caches and dictionary
            // growth allocate once. The first tick also sends every object's offset from its seed
            // pose, which promotes some past the delta range and logs a one-time warning.
            for (int tick = 1; tick <= 3; tick++)
            {
                MoveAll(0.05f * tick);
                manager.CaptureTickForTests();
            }

            MoveAll(0.2f);
            Assert.That(() => manager.CaptureTickForTests(), Is.Not.AllocatingGCMemory());
        }
    }
}
