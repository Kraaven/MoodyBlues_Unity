using System;
using System.Collections;
using System.Collections.Generic;
using System.Net.WebSockets;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace MoodyBlues.Tests.PlayMode
{
    /// <summary>
    /// The streamer and the maintenance system against a real WebSocket on the loopback interface:
    /// reconnect resync, terminal closes, the bounded synchronous flush, resume.
    /// </summary>
    [TestFixture]
    public sealed class StreamerTransportTests
    {
        private LoopbackServer _server;
        private MoodyBluesStreamer _streamer;
        private readonly List<string> _audit = new List<string>();
        private readonly List<string> _console = new List<string>();
        private bool _auditWasEnabled;

        [SetUp]
        public void SetUp()
        {
            _audit.Clear();
            _console.Clear();
            _auditWasEnabled = MoodyBluesAudit.Enabled;
            MoodyBluesAudit.Enabled = true;
            MoodyBluesAudit.Reported += OnAudit;
            Application.logMessageReceived += OnLog;
            _server = new LoopbackServer();
            _streamer = new MoodyBluesStreamer(_server.Uri, "token", 40f);
        }

        [TearDown]
        public void TearDown()
        {
            _streamer?.Dispose();
            _server?.Dispose();
            MoodyBluesAudit.Reported -= OnAudit;
            MoodyBluesAudit.Enabled = _auditWasEnabled;
            Application.logMessageReceived -= OnLog;
        }

        private void OnAudit(AuditEntry e)
        {
            if (e.Category == AuditCategory.Connection) _audit.Add(e.Key);
        }

        private void OnLog(string message, string stackTrace, LogType type) => _console.Add(message);

        private int Count(string key) => _audit.FindAll(k => k == key).Count;

        private void AssertNoRoutineConsoleLines() =>
            Assert.IsFalse(_console.Exists(m => m.Contains("connected to") || m.Contains("server closed")), string.Join("\n", _console));

        private static IEnumerator WaitFor(Func<bool> condition, float seconds = 10f)
        {
            double end = Time.realtimeSinceStartupAsDouble + seconds;
            while (!condition() && Time.realtimeSinceStartupAsDouble < end) yield return null;
            Assert.IsTrue(condition(), "timed out waiting for the condition");
        }

        private IEnumerator Connect()
        {
            System.Threading.Tasks.Task<bool> connect = _streamer.ConnectAsync();
            yield return WaitFor(() => connect.IsCompleted);
            Assert.IsTrue(connect.Result, "connect failed");
        }

        [UnityTest]
        public IEnumerator FirstConnect_DoesNotRequestAResync_EveryReconnectDoes()
        {
            yield return Connect();
            Assert.IsFalse(_streamer.ConsumeResyncRequest(), "the first connect needs no resync");

            yield return Connect(); // what the reconnect loop does
            Assert.IsTrue(_streamer.ConsumeResyncRequest(), "every reconnect asks for a resync");
            Assert.IsFalse(_streamer.ConsumeResyncRequest(), "consumed once");
        }

        [UnityTest]
        public IEnumerator BeginSession_IsTheFirstMessage_EvenWithEventsBufferedBeforeTheConnection()
        {
            Assert.IsFalse(_streamer.IsConnected);
            _streamer.EnqueueKeepAlive(1.0);
            yield return Connect();
            Assert.IsTrue(_streamer.IsConnected);

            _streamer.FlushTail();
            yield return WaitFor(() => _server.MessagesOf(0).Count >= 2);

            var messages = _server.MessagesOf(0);
            Assert.AreEqual((byte)Serializer.EventType.BeginSession, messages[0][0]);
            Assert.AreEqual((byte)Serializer.EventType.TimeStamp, messages[1][0]);
        }

        [UnityTest]
        public IEnumerator ServerClose_PolicyViolation_IsTerminal_AndNeverReconnects()
        {
            yield return Connect();
            _ = _server.CloseAsync(0, WebSocketCloseStatus.PolicyViolation, "session size limit reached");

            yield return WaitFor(() => _streamer.State == RecordingState.Failed);
            Assert.IsTrue(_streamer.IsTerminal);
            StringAssert.Contains("session size limit reached", _streamer.TerminalCloseReason);

            var maintenance = new MoodyBluesMaintenanceSystem(_streamer);
            maintenance.Tick(10f, 0.0);
            yield return null;
            Assert.AreEqual(1, _server.Connections, "a terminal close must not be retried");

            var again = _streamer.ConnectAsync();
            yield return WaitFor(() => again.IsCompleted);
            Assert.IsFalse(again.Result);
        }

        [UnityTest]
        public IEnumerator ServerClose_ProtocolError_IsTerminal()
        {
            yield return Connect();
            _ = _server.CloseAsync(0, WebSocketCloseStatus.ProtocolError, "bad protocol");
            yield return WaitFor(() => _streamer.IsTerminal);
            Assert.AreEqual(RecordingState.Failed, _streamer.State);
        }

        [UnityTest]
        public IEnumerator ServerClose_TryAgainLater_Reconnects()
        {
            yield return Connect();
            _ = _server.CloseAsync(0, (WebSocketCloseStatus)1013, "disk low");
            yield return WaitFor(() => !_streamer.IsConnected);
            Assert.IsFalse(_streamer.IsTerminal, "1013 is a retry, not the end");
            Assert.AreNotEqual(RecordingState.Failed, _streamer.State);
        }

        [UnityTest]
        public IEnumerator FlushWithNoBudget_AbortsTheSocket_AndKeepsTheUnsentBytes()
        {
            yield return Connect();
            for (int i = 0; i < 50; i++) _streamer.EnqueueKeepAlive(i);
            int before = _streamer.PeekBufferedForTests().Length;
            Assert.Greater(before, 0);

            _streamer.FlushTailBlocking(TimeSpan.Zero);

            Assert.IsFalse(_streamer.IsConnected, "a flush that cannot finish aborts the socket so it can reconnect");
            Assert.AreEqual(before, _streamer.PeekBufferedForTests().Length, "bytes that were not sent are never released");
        }

        [UnityTest]
        public IEnumerator FlushWithinBudget_SendsAndReleases()
        {
            yield return Connect();
            for (int i = 0; i < 10; i++) _streamer.EnqueueKeepAlive(i);

            _streamer.FlushTailBlocking(TimeSpan.FromSeconds(2));

            Assert.IsTrue(_streamer.IsConnected);
            Assert.AreEqual(0, _streamer.PeekBufferedForTests().Length);
            yield return WaitFor(() => _server.MessagesOf(0).Count >= 2);
        }

        [UnityTest]
        public IEnumerator Resume_ReconnectsAtOnce_WithoutWaitingForTheKeepAliveInterval()
        {
            yield return Connect();
            var maintenance = new MoodyBluesMaintenanceSystem(_streamer);

            _server.Kill(0);
            yield return WaitFor(() => !_streamer.IsConnected);

            maintenance.OnResumed(0.0); // no 5 s keepalive wait
            yield return WaitFor(() => _server.Connections == 2, 15f);
            yield return WaitFor(() => _streamer.IsConnected);
            Assert.IsTrue(_streamer.ConsumeResyncRequest());
            maintenance.Abort();
        }

        [UnityTest]
        public IEnumerator ConnectAndStop_IsOneOpenAndOneClosedEntry_AndNothingInTheConsole()
        {
            yield return Connect();
            var stop = _streamer.ShutdownAsync(TimeSpan.FromSeconds(5));
            yield return WaitFor(() => stop.IsCompleted);
            _streamer.Dispose();
            yield return null; // the receive loop's continuation

            Assert.AreEqual(1, Count("connection:open"));
            Assert.AreEqual(1, Count("connection:closed"));
            AssertNoRoutineConsoleLines();
        }

        [UnityTest]
        public IEnumerator ServerClose_ThenDispose_IsOneClosedEntry()
        {
            yield return Connect();
            _ = _server.CloseAsync(0, WebSocketCloseStatus.NormalClosure, "bye");
            yield return WaitFor(() => Count("connection:closed") == 1);
            _streamer.Dispose();

            Assert.AreEqual(1, Count("connection:closed"));
            AssertNoRoutineConsoleLines();
        }

        [UnityTest]
        public IEnumerator Reconnect_ClosesThePreviousConnectionsEntry()
        {
            yield return Connect();
            yield return Connect();
            Assert.AreEqual(2, Count("connection:open"));
            Assert.AreEqual(1, Count("connection:closed"));

            _streamer.Dispose();
            Assert.AreEqual(2, Count("connection:closed"));
        }

        [Test]
        public void NeverConnected_HasNoClosedEntry()
        {
            _streamer.Dispose();
            Assert.AreEqual(0, _audit.Count);
        }

        [Test]
        public void ReconnectBackoff_Is_1_2_4_8_ThenEvery8Seconds_ForAbout60Seconds()
        {
            Assert.AreEqual(new[] { 1000, 2000, 4000, 8000, 8000, 8000 },
                new[] { MoodyBluesMaintenanceSystem.BackoffMillis(0), MoodyBluesMaintenanceSystem.BackoffMillis(1),
                        MoodyBluesMaintenanceSystem.BackoffMillis(2), MoodyBluesMaintenanceSystem.BackoffMillis(3),
                        MoodyBluesMaintenanceSystem.BackoffMillis(4), MoodyBluesMaintenanceSystem.BackoffMillis(50) });
            Assert.AreEqual(TimeSpan.FromSeconds(60), MoodyBluesMaintenanceSystem.ReconnectWindow);
        }

        [Test]
        public void RingBuffer_IsAtLeastOneMegabyte()
        {
            Assert.GreaterOrEqual(_streamer.BufferCapacityForTests, 1024 * 1024);
        }
    }
}
