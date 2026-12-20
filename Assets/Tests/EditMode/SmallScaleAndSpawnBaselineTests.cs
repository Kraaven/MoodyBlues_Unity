using System;
using NUnit.Framework;
using UnityEngine;

namespace MoodyBlues.Tests
{
    /// <summary>Small scales are sent absolute (delta step too coarse), and spawns baseline on the decoded pose.</summary>
    [TestFixture]
    public sealed class SmallScaleAndSpawnBaselineTests
    {
        [SetUp]
        public void SetUp()
        {
            Serializer.ConfigureRanges(500f, -1f, 10f, 1.5f, 0.25f, 2f, 1f);
        }

        private static TransformEncodeResult EncodeScale(Vector3 previous, Vector3 current, out byte eventType)
        {
            var data = new TransformData
            {
                ObjectId = 7,
                ScaleChanged = true,
                currentPosition = Vector3.zero,
                previousPosition = Vector3.zero,
                currentRotation = Quaternion.identity,
                previousRotation = Quaternion.identity,
                currentScale = current,
                previousScale = previous,
            };
            var buffer = new byte[Serializer.MaxEventSize];
            TransformEncodeResult result = TransformEventDispatcher.SerializeBestFitEvent(7, in data, buffer);
            eventType = buffer[0];
            return result;
        }

        [Test]
        public void SmallScale_TinyChange_IsSeenByTheGate_AndSentAbsolute()
        {
            var last = new Vector3(0.01f, 0.01f, 0.01f);
            var current = new Vector3(0.013f, 0.013f, 0.013f);
            Assert.IsTrue(Serializer.ChangeGate.ScaleChanged(current, last), "0.01 -> 0.013 used to round to zero in the delta step");

            TransformEncodeResult result = EncodeScale(last, current, out byte type);
            Assert.AreEqual((byte)Serializer.EventType.TrueUniformScale, type);
            Assert.AreEqual(0.013f, result.Scale.x, Serializer.AbsoluteScaleStep);
        }

        [Test]
        public void SmallScale_ShrinkingToNearZero_NeverDecodesNegative()
        {
            TransformEncodeResult result = EncodeScale(new Vector3(0.005f, 0.005f, 0.005f), new Vector3(0.001f, 0.001f, 0.001f), out byte type);
            Assert.AreEqual((byte)Serializer.EventType.TrueUniformScale, type);
            Assert.AreEqual(0.001f, result.Scale.x, Serializer.AbsoluteScaleStep);
            Assert.GreaterOrEqual(result.Scale.x, 0f);
        }

        [Test]
        public void SmallScale_NonUniform_UsesTheAbsoluteScaleEvent()
        {
            EncodeScale(Vector3.one * 0.05f, new Vector3(0.02f, 0.03f, 0.04f), out byte type);
            Assert.AreEqual((byte)Serializer.EventType.TrueScale, type);
        }

        [Test]
        public void SmallScale_AtRest_SendsNothing_AfterTheAbsoluteEventBecomesTheBaseline()
        {
            var current = new Vector3(0.0123f, 0.0123f, 0.0123f);
            TransformEncodeResult sent = EncodeScale(Vector3.one * 0.5f, current, out _);
            Vector3 baseline = sent.Scale;

            for (int i = 0; i < 20; i++)
            {
                Assert.IsFalse(Serializer.ChangeGate.ScaleChanged(current, baseline), "an unchanged small scale must stay silent");
            }

            // The load-time seed is the raw float: equal to the current value, so also silent.
            Assert.IsFalse(Serializer.ChangeGate.ScaleChanged(current, current));
        }

        [Test]
        public void LargeScale_KeepsTheDeltaBehaviour()
        {
            Assert.IsFalse(Serializer.ChangeGate.ScaleChanged(Vector3.one * 1.003f, Vector3.one), "below half a delta step");
            EncodeScale(Vector3.one, Vector3.one * 1.05f, out byte type);
            Assert.AreEqual((byte)Serializer.EventType.DeltaUniformScale, type);
        }

        [Test]
        public void SmallScaleThreshold_CoversTheSmallComponentOfAnyAxis()
        {
            Assert.IsTrue(DeltaChangeGate.IsSmallScale(new Vector3(5f, 5f, 0.1f)));
            Assert.IsFalse(DeltaChangeGate.IsSmallScale(new Vector3(0.3f, -0.9f, 5f)));
        }

        [Test]
        public void EnqueueInstantiate_ReturnsTheDecodedPose_NotTheTrueFloat()
        {
            var streamer = new MoodyBluesStreamer(new Uri("ws://localhost:1/stream"), "t", 40f);
            try
            {
                var position = new Vector3(12.3456f, 1.2345f, -77.7777f);
                var scale = new Vector3(1.2345f, 1.2345f, 1.2345f);
                TransformEncodeResult result = streamer.EnqueueInstantiateObject(9, 3, 0, position, Quaternion.Euler(10f, 20f, 30f), scale);

                Assert.IsFalse(result.HardClamped);
                Assert.AreNotEqual(position, result.Position, "the receiver holds the quantized value");
                Assert.Less(Vector3.Distance(position, result.Position), 0.05f);

                byte[] bytes = streamer.PeekBufferedForTests();
                int offset = Serializer.TimeStampSize;
                Assert.IsTrue(Serializer.TryDecodeInstantiatePose(new ReadOnlySpan<byte>(bytes, offset, Serializer.InstantiateObjectSize), out Vector3 p, out Quaternion r, out Vector3 s));
                Assert.AreEqual(p, result.Position);
                Assert.AreEqual(r, result.Rotation);
                Assert.AreEqual(s, result.Scale);
            }
            finally
            {
                streamer.Dispose();
            }
        }

        [Test]
        public void EnqueueInstantiate_OutOfRange_IsHardClamped_AndTheBaselineIsTheClampedValue()
        {
            var streamer = new MoodyBluesStreamer(new Uri("ws://localhost:1/stream"), "t", 40f);
            try
            {
                TransformEncodeResult result = streamer.EnqueueInstantiateObject(9, 3, 0, new Vector3(9000f, 0f, 0f), Quaternion.identity, Vector3.one);
                Assert.IsTrue(result.HardClamped);
                Assert.LessOrEqual(result.Position.x, 500.01f, "the receiver holds the clamped value");
            }
            finally
            {
                streamer.Dispose();
            }
        }
    }
}
