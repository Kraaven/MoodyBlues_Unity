using System;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace MoodyBlues.Tests
{
    public class NetworkGuardTests
    {
        [Test]
        public void TheGuardIsOn_ForTheTestAssemblies()
        {
            Assert.IsTrue(MoodyBluesNetworkGuard.LoopbackOnly);
        }

        [Test]
        public void ARemoteHost_IsRefusedLoudly()
        {
            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("tried to contact"));
            Assert.Throws<InvalidOperationException>(() => MoodyBluesNetworkGuard.Check(new Uri("wss://example.com/stream")));
        }

        [TestCase("ws://127.0.0.1:5000/x")]
        [TestCase("ws://localhost:5000/x")]
        [TestCase("ws://[::1]:5000/x")]
        public void Loopback_IsAllowed(string uri)
        {
            Assert.DoesNotThrow(() => MoodyBluesNetworkGuard.Check(new Uri(uri)));
        }
    }
}
