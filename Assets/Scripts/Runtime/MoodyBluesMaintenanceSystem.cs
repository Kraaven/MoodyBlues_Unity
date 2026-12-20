using System;
using System.Threading.Tasks;
using UnityEngine;

namespace MoodyBlues
{
    /// <summary>
    /// Owns the connection's lifetime, separately from the flush path that moves bulk data.
    ///
    /// The split exists because "is the connection alive" and "is there data worth sending" are
    /// different questions, and conflating them is what made a quiet scene undetectable: with
    /// flushing gated on a full 8KB packet, a scene with one slow-moving object took longer to
    /// fill a packet than the receiver's inactivity timeout, so the receiver closed a perfectly
    /// healthy session. A fixed-interval keepalive decouples the two.
    ///
    /// It has to be an application-level event rather than a WebSocket ping: the receiver re-arms
    /// its inactivity timer only on a fully decoded message, so protocol-level pings would not
    /// reset it.
    ///
    /// Not a MonoBehaviour -- it is driven by <c>Tick</c> from MoodyBluesSessionManager, which
    /// keeps it unit-testable and avoids a second component to wire up in the scene.
    /// </summary>
    public sealed class MoodyBluesMaintenanceSystem
    {
        /// <summary>
        /// Keepalive cadence. Must stay comfortably under the receiver's inactivity timeout, and
        /// it also bounds how much buffered data a crash or force-quit can lose, since each tick
        /// opportunistically flushes the tail.
        /// </summary>
        public const double KeepAliveIntervalSeconds = 5.0;

        /// <summary>
        /// How long a lost connection is retried, in real time. The backend keeps a session open for
        /// 60 s without a message, so retrying for about as long loses nothing it would not lose anyway.
        /// </summary>
        public static readonly TimeSpan ReconnectWindow = TimeSpan.FromSeconds(60);

        /// <summary>A send on the socket for longer than this means the uplink is dead.</summary>
        private static readonly TimeSpan SendStallLimit = TimeSpan.FromSeconds(15);

        // 1 s, 2 s, 4 s, 8 s, then every 8 s until the window closes.
        private const int MaxBackoffMillis = 8000;

        /// <summary>The wait before retry number <paramref name="attempt"/> (0-based).</summary>
        public static int BackoffMillis(int attempt) =>
            attempt >= 3 ? MaxBackoffMillis : 1000 << Math.Max(0, attempt);

        private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Budget for <see cref="EndAsync"/>. Longer than CloseTimeout because nothing is blocked
        /// while it runs, and a full buffer on a slow headset connection can take a few seconds.
        /// </summary>
        private static readonly TimeSpan AsyncStopTimeout = TimeSpan.FromSeconds(10);

        private readonly MoodyBluesStreamer _streamer;

        private double _keepAliveAccumulator;
        private bool _ended;
        private bool _stopping;
        private bool _reconnecting;
        private int _reconnectAttempt;

        // Start of the current retry window; null while connected. Wall-clock (real) time, so it
        // does not depend on the attempt count and OnResumed can restart it after a pause.
        private DateTime? _reconnectWindowStartUtc;

        public MoodyBluesMaintenanceSystem(MoodyBluesStreamer streamer)
        {
            _streamer = streamer;
        }

        /// <summary>
        /// Opens the connection, retrying with backoff until <paramref name="deadlineUtc"/>. If no
        /// attempt succeeds by then the streamer is marked Failed, which MoodyBluesSessionManager
        /// treats as a failed start. BeginSession is emitted by the streamer on success.
        /// </summary>
        public async void StartAsync(DateTime deadlineUtc)
        {
            // async void: nothing awaits session startup, so the body is fully wrapped.
            // _reconnecting is held for the whole loop so Tick's reconnect path stays out of it.
            if (_reconnecting || _ended) return;
            _reconnecting = true;

            try
            {
                int attempt = 0;
                while (!_ended)
                {
                    if (await _streamer.ConnectAsync()) return;
                    if (_ended) return;

                    int delay = BackoffMillis(attempt);
                    attempt++;

                    if (DateTime.UtcNow + TimeSpan.FromMilliseconds(delay) >= deadlineUtc)
                    {
                        _streamer.NotifyFailed();
                        Debug.LogError(
                            "MoodyBluesMaintenanceSystem: could not connect to the backend within the start " +
                            "timeout. This recording was not started.");
                        return;
                    }

                    Debug.LogWarning($"MoodyBluesMaintenanceSystem: connect attempt {attempt} failed, retrying in {delay}ms.");
                    await Task.Delay(delay);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"MoodyBluesMaintenanceSystem: failed to start the recording - {ex}");
                if (!_ended) _streamer.NotifyFailed();
            }
            finally
            {
                _reconnecting = false;
            }
        }

        /// <summary>
        /// Called once per frame by MoodyBluesSessionManager.
        /// </summary>
        /// <param name="unscaledDeltaTime">
        /// Real elapsed time, deliberately NOT scaled: a game paused with timeScale 0 still has to
        /// hold its connection open, and a scaled delta would stop the keepalive exactly when the
        /// capture loop also goes quiet -- the one combination guaranteed to trip the receiver's
        /// inactivity timeout.
        /// </param>
        /// <param name="gameTimeSeconds">
        /// Game clock for the TimeStamp accompanying the keepalive, matching every other event.
        /// During a pause this repeats, which correctly tells the receiver time is not advancing.
        /// </param>
        public void Tick(float unscaledDeltaTime, double gameTimeSeconds)
        {
            if (_ended) return;

            _streamer.AbortIfSendStalled(SendStallLimit);

            _keepAliveAccumulator += unscaledDeltaTime;
            if (_keepAliveAccumulator < KeepAliveIntervalSeconds) return;
            _keepAliveAccumulator = 0.0;

            if (!_streamer.IsConnected)
            {
                if (!_streamer.IsTerminal) BeginReconnect();
                return;
            }

            _reconnectAttempt = 0;
            _reconnectWindowStartUtc = null;
            _streamer.EnqueueKeepAlive(gameTimeSeconds);

            // Push whatever is pending, not just a full packet. Bounds crash loss to one interval.
            _streamer.FlushTail();
        }

        /// <summary>
        /// The app went to the background (OnApplicationPause(true)): sends the buffered tail now,
        /// blocking for a short bound, because the OS may suspend the process before an
        /// asynchronous send completes.
        /// </summary>
        public void OnPaused()
        {
            if (_ended || !_streamer.IsConnected) return;
            _streamer.FlushTailBlocking(MoodyBluesStreamer.PauseFlushTimeout);
        }

        /// <summary>
        /// The app came back to the foreground: checks the connection at once instead of at the next
        /// keepalive, since a socket that died while suspended still reads as open until something
        /// is sent on it. A retry already running gets a fresh window starting now, so time spent
        /// suspended does not count against it.
        /// </summary>
        public void OnResumed(double gameTimeSeconds)
        {
            if (_ended) return;

            if (_reconnecting)
            {
                _reconnectWindowStartUtc = DateTime.UtcNow;
                _reconnectAttempt = 0;
                return;
            }

            // Due now: the keepalive (a send, which is what exposes a dead socket) and, if the
            // socket is already known to be down, the reconnect.
            _keepAliveAccumulator = KeepAliveIntervalSeconds;
            Tick(0f, gameTimeSeconds);
        }

        /// <summary>
        /// Emits EndSession, flushes it, and closes the socket. Idempotent.
        ///
        /// A stream that stops *without* EndSession is meaningful to a receiver -- it means the
        /// session was truncated rather than finished -- so this must only be called on a genuine,
        /// orderly end.
        /// </summary>
        public void End(Serializer.SessionEndReason reason, long deltaPromotions, long rotationWidenings, long hardClamps)
        {
            if (_ended) return;
            _ended = true;

            try
            {
                if (_streamer.IsConnected)
                {
                    _streamer.EnqueueEndSession(reason, deltaPromotions, rotationWidenings, hardClamps);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"MoodyBluesMaintenanceSystem: could not write EndSession - {ex.Message}");
            }

            // Shutdown flushes synchronously, so the EndSession just written goes out with it.
            _streamer.Shutdown(CloseTimeout);
            _streamer.Dispose();
        }

        /// <summary>
        /// Non-blocking <see cref="End"/>. Resolves to true only if EndSession was written,
        /// everything buffered was sent, and the server acknowledged the close.
        ///
        /// If the connection is down and being re-established, this waits for the reconnect (or
        /// starts one) before writing EndSession, all within <see cref="AsyncStopTimeout"/>.
        /// Writing EndSession later is safe: the caller detaches this streamer as soon as the call
        /// returns, so nothing else is written into it after this point.
        /// </summary>
        public async Task<bool> EndAsync(Serializer.SessionEndReason reason, long deltaPromotions, long rotationWidenings, long hardClamps)
        {
            if (_ended || _stopping) return false;
            _stopping = true;

            DateTime deadlineUtc = DateTime.UtcNow + AsyncStopTimeout;
            bool wroteEndSession = false;
            try
            {
                if (!_streamer.IsConnected && _streamer.State != RecordingState.Failed)
                {
                    BeginReconnect(); // no-op if a reconnect is already running
                    while (!_streamer.IsConnected && _streamer.State != RecordingState.Failed && DateTime.UtcNow < deadlineUtc)
                    {
                        await Task.Delay(100);
                    }
                }

                // From here on the reconnect loop and Tick stand down.
                _ended = true;

                if (_streamer.IsConnected)
                {
                    _streamer.EnqueueEndSession(reason, deltaPromotions, rotationWidenings, hardClamps);
                    wroteEndSession = true;
                }
            }
            catch (Exception ex)
            {
                _ended = true;
                Debug.LogWarning($"MoodyBluesMaintenanceSystem: could not write EndSession - {ex.Message}");
            }

            try
            {
                TimeSpan remaining = deadlineUtc - DateTime.UtcNow;
                if (remaining < CloseTimeout) remaining = CloseTimeout;
                bool delivered = await _streamer.ShutdownAsync(remaining);
                return delivered && wroteEndSession;
            }
            finally
            {
                _streamer.Dispose();
            }
        }

        /// <summary>Tears the connection down without EndSession, for a start that never completed.</summary>
        public void Abort()
        {
            if (_ended) return;
            _ended = true;
            _streamer.Dispose();
        }

        private async void BeginReconnect()
        {
            // async void: fire-and-forget retry loop, fully wrapped.
            if (_reconnecting || _ended || _streamer.IsTerminal) return;
            _reconnecting = true;
            _reconnectAttempt = 0;
            _reconnectWindowStartUtc ??= DateTime.UtcNow;

            try
            {
                while (!_ended && !_streamer.IsTerminal)
                {
                    TimeSpan elapsed = DateTime.UtcNow - _reconnectWindowStartUtc.Value;
                    int delay = BackoffMillis(_reconnectAttempt);
                    if (elapsed + TimeSpan.FromMilliseconds(delay) > ReconnectWindow) break;

                    _reconnectAttempt++;

                    _streamer.NotifyReconnecting();
                    Debug.LogWarning(
                        $"MoodyBluesMaintenanceSystem: connection lost, retrying in {delay}ms " +
                        $"(attempt {_reconnectAttempt}, {elapsed.TotalSeconds:0}s of {ReconnectWindow.TotalSeconds:0}s used). " +
                        "Events keep buffering meanwhile.");

                    await Task.Delay(delay);
                    if (_ended || _streamer.IsTerminal) return;

                    if (await _streamer.ConnectAsync())
                    {
                        Debug.Log("MoodyBluesMaintenanceSystem: reconnected.");
                        _reconnectAttempt = 0;
                        _reconnectWindowStartUtc = null;
                        return;
                    }

                    // OnResumed may have restarted the window while this attempt was in flight;
                    // the loop reads it afresh each time round.
                }

                if (!_ended && !_streamer.IsTerminal)
                {
                    _streamer.NotifyFailed();
                    Debug.LogError(
                        $"MoodyBluesMaintenanceSystem: gave up reconnecting after {ReconnectWindow.TotalSeconds:0}s. " +
                        "Recording has stopped for this run; the backend keeps what it received and marks " +
                        "the recording as truncated.");
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"MoodyBluesMaintenanceSystem: reconnect loop failed - {ex}");
            }
            finally
            {
                _reconnecting = false;
            }
        }
    }
}
