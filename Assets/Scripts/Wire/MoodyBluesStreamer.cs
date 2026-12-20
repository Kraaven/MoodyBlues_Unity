using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace MoodyBlues
{
    /// <summary>Observable connection state, so a host game can tell recording has stopped.</summary>
    public enum RecordingState
    {
        Connecting,
        Recording,
        Reconnecting,
        Stopped,

        /// <summary>Gave up reconnecting. Events are still buffered but nothing is being sent.</summary>
        Failed
    }

    /// <summary>
    /// Transport for the outbound event stream: owns the WebSocket, the ring buffer events are
    /// packed into, and the single pump that moves bytes out. EnqueueXxx serializes inline on the
    /// calling thread (expected to be the main thread, see MoodyBluesSessionManager.CaptureTick)
    /// straight into the ring buffer. See Spec.md Section 6.
    ///
    /// Policy -- when to connect, when to emit session events, when to flush a partial buffer --
    /// belongs to <see cref="MoodyBluesMaintenanceSystem"/>, not here. This class only does what
    /// it is told, and is the single place that touches the socket.
    ///
    /// Every send funnels through <see cref="PumpSendsAsync"/> because ClientWebSocket does not
    /// support concurrent sends: with a capture-driven flush and a timer-driven keepalive both
    /// wanting the socket, one serialized pump is the only safe arrangement.
    /// </summary>
    public sealed class MoodyBluesStreamer : IDisposable
    {
        // At least 1 MB, enough for the start-of-recording snapshot of roughly 55k changed
        // objects (19 bytes each) while the socket is still connecting, and at least four
        // messages, so a full message can be sending while the next ones fill. Larger snapshots
        // fall back to the overflow handling in EventSendBuffer.TryWrite, which drops the oldest
        // unsent events.
        private const int MinRingBufferCapacity = 1024 * 1024;

        /// <summary>
        /// How long a synchronous flush on buffer overflow may block the main thread. Past it the
        /// socket is aborted (it is not draining), the overflow becomes a drop plus a resync request,
        /// and the reconnect logic takes over.
        /// </summary>
        public static readonly TimeSpan OverflowFlushTimeout = TimeSpan.FromSeconds(1);

        /// <summary>Longest a single connection attempt may take.</summary>
        public static readonly TimeSpan ConnectAttemptTimeout = TimeSpan.FromSeconds(15);

        /// <summary>Bound on the synchronous tail flush when the app is paused (see <see cref="FlushTailBlocking"/>).</summary>
        public static readonly TimeSpan PauseFlushTimeout = TimeSpan.FromMilliseconds(500);
        private const int RingBufferMessages = 4;

        /// <summary>Default message size, used when no config is given.</summary>
        public const int DefaultPacketSize = 8 * 1024;

        private readonly int PacketSize;

        private ClientWebSocket _socket;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private CancellationToken _socketToken => _cts.Token;

        // Only used to receive control frames (Ping/Close), never application data -- see ReceiveLoopAsync.
        private readonly byte[] _receiveScratch = new byte[256];

        private readonly EventSendBuffer _buffer;

        // Guards the pump. Not a lock: everything here runs on the main thread except the awaited
        // SendAsync itself, so a flag is sufficient and cheaper.
        private bool _sendPumpRunning;
        private bool _sendRequested;

        // The send currently on the socket that has not been released from the buffer yet; the
        // buffer tracks how many bytes it carries (none for BeginSession, which bypasses the
        // buffer). Shutdown needs this: it runs on the main thread and blocks, so the pump's
        // continuation (which would release the chunk) cannot run until Shutdown returns. Shutdown
        // therefore waits for this send itself and releases the chunk on the pump's behalf.
        private Task _inFlightSend;

        // Set by Shutdown. Tells a pump that resumes afterwards that its chunk has already been
        // handled and it must not release it again or send anything more.
        private bool _shuttingDown;

        private readonly Uri _webSocketUri;
        // Sent as a header, not in the URL, so it stays out of proxy and access logs.
        private readonly string _streamToken;
        private readonly float _captureHz;
        private bool _disposed;

        private bool _resyncRequested;
        private bool _warnedDropping;

        // True once BeginSession has been sent on the current socket. The socket reports Open as soon
        // as the handshake completes, which can be a moment before ConnectAsync's continuation runs
        // on the main thread; without this flag a LateUpdate flush in that gap would put capture
        // data on the wire ahead of BeginSession.
        private bool _ready;
        private int _connectCount;

        // When the pump's current send started; a send stuck for too long means a dead uplink.
        private DateTime _sendStartedUtc;

        /// <summary>
        /// Set when the server closed the connection with a status that means the recording is over
        /// (PolicyViolation: size/duration limit, storage full, paused, suspended; ProtocolError).
        /// Null otherwise. The streamer is then Failed and must not be reconnected.
        /// </summary>
        public string TerminalCloseReason { get; private set; }

        public bool IsTerminal => TerminalCloseReason != null;

        /// <summary>The refusal was "session already ended" (HTTP 401): a fresh recording may be started.</summary>
        public bool SessionSealed { get; private set; }

#if UNITY_EDITOR
        /// <summary>Events and bytes handed to the buffer so far (the runtime profiler's throughput figures).</summary>
        internal long EnqueuedEvents { get; private set; }

        internal long EnqueuedBytes { get; private set; }
#endif

        public RecordingState State { get; private set; } = RecordingState.Connecting;

        /// <summary>Raised on the main thread whenever <see cref="State"/> changes.</summary>
        public event Action<RecordingState> StateChanged;

        /// <summary>True when the socket is open and BeginSession has been sent on it, so data may flow.</summary>
        public bool IsConnected => _ready && _socket != null && _socket.State == WebSocketState.Open;

        public MoodyBluesStreamer(Uri webSocketUri, string streamToken, float captureHz, int packetSize = DefaultPacketSize)
        {
            _webSocketUri = webSocketUri;
            _streamToken = streamToken;
            _captureHz = captureHz;
            PacketSize = Math.Max(1024, packetSize);
            _buffer = new EventSendBuffer(Math.Max(MinRingBufferCapacity, PacketSize * RingBufferMessages));
        }

        private void SetState(RecordingState state)
        {
            if (State == state) return;
            State = state;
            try
            {
                StateChanged?.Invoke(state);
            }
            catch (Exception ex)
            {
                // A subscriber throwing must not take down the recorder.
                Debug.LogError($"MoodyBluesStreamer: StateChanged subscriber threw - {ex}");
            }
        }

        #region Connection

        /// <summary>
        /// Connects, then sends BeginSession directly on the socket before the pump is allowed to
        /// run. BeginSession has to be the first event a receiver decodes on this connection,
        /// because it declares the quantization ranges every later value depends on -- so it
        /// deliberately bypasses the ring buffer, which may already hold capture events written
        /// while the connection was still being established.
        /// </summary>
        public async Task<bool> ConnectAsync()
        {
            if (_disposed || IsTerminal) return false;

            MoodyBluesNetworkGuard.Check(_webSocketUri);
            _ready = false;
            _socket?.Dispose();
            _socket = new ClientWebSocket();
            if (!string.IsNullOrEmpty(_streamToken))
            {
                _socket.Options.SetRequestHeader(MoodyBluesHttpClient.StreamTokenHeader, _streamToken);
            }

            try
            {
                // Bounded, or a dead network could hold the retry loop on one attempt for minutes.
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_socketToken);
                connectCts.CancelAfter(ConnectAttemptTimeout);
                await _socket.ConnectAsync(_webSocketUri, connectCts.Token);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"MoodyBluesStreamer: connect to {_webSocketUri} failed - {ex.Message}");
                int status = RefusedHttpStatus(_socket);

                // The refused upgrade's HTTP status (ClientWebSocket.HttpStatusCode; 0 when there was
                // no HTTP response). 401: the session is over (sealed). 403: the project is paused or
                // suspended. Both end the recording; 507 (storage full) and the rest are retried.
                if (status == 401)
                {
                    SessionSealed = true;
                    MarkTerminal("the server has already ended this session (HTTP 401)");
                }
                else if (status == 403)
                {
                    MarkTerminal("the server refused the stream: the project is paused or suspended (HTTP 403)");
                }
                return false;
            }

            // Claim the pump so nothing can interleave with the handshake event.
            _sendPumpRunning = true;
            try
            {
                var scratch = new byte[Serializer.BeginSessionSize];
                int size = Serializer.SerializeBeginSession(_captureHz, scratch);
                _sendStartedUtc = DateTime.UtcNow;
                _inFlightSend = _socket.SendAsync(
                    new ArraySegment<byte>(scratch, 0, size),
                    WebSocketMessageType.Binary,
                    endOfMessage: true,
                    _socketToken);
                await _inFlightSend;
                _inFlightSend = null;
            }
            catch (Exception ex)
            {
                _inFlightSend = null;
                Debug.LogWarning($"MoodyBluesStreamer: failed to send BeginSession - {ex.Message}");
                _sendPumpRunning = false;
                return false;
            }

            _sendPumpRunning = false;
            _ready = true;

            // A send that completed is not a send that arrived, and events buffered while down may
            // have been written to a connection that was already dead. Every reconnect therefore
            // asks for a resync (transforms plus the session's lifecycle state).
            _connectCount++;
            if (_connectCount > 1)
            {
                _resyncRequested = true;
            }

            Debug.Log($"MoodyBluesStreamer: connected to {_webSocketUri}, protocol v{Serializer.ProtocolVersion}.");
            SetState(RecordingState.Recording);
            ReceiveLoopAsync();
            return true;
        }

        public void NotifyReconnecting() => SetState(RecordingState.Reconnecting);

        public void NotifyFailed() => SetState(RecordingState.Failed);

        /// <summary>
        /// Perpetually awaits ReceiveAsync so ClientWebSocket can service the server's keepalive
        /// PING/PONG. This connection is send-only from our side, but ClientWebSocket only replies
        /// to a PING while a ReceiveAsync is actually pending -- without this loop the server's
        /// ping_timeout eventually elapses with no PONG seen and force-closes the connection.
        /// </summary>
        private async void ReceiveLoopAsync()
        {
            // async void: nothing awaits this, so an escaping exception would be unobserved.
            try
            {
                while (_socket != null && _socket.State == WebSocketState.Open)
                {
                    WebSocketReceiveResult result = await _socket.ReceiveAsync(_receiveScratch, _socketToken);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        OnServerClosed(result.CloseStatus, result.CloseStatusDescription);
                        return;
                    }
                    // The server sends a one-byte KeepAlive every few seconds so proxies (Cloudflare)
                    // see traffic from the origin side; nothing else is expected. Discard it all.
                }
            }
            catch (OperationCanceledException) { /* expected on Dispose */ }
            catch (ObjectDisposedException) { /* expected if Dispose ran mid-receive */ }
            catch (Exception ex)
            {
                Debug.LogWarning($"MoodyBluesStreamer: receive loop ended - {ex.Message}");
            }
        }

        /// <summary>
        /// The server closed the connection. PolicyViolation (1008) and ProtocolError (1002) mean the
        /// recording is over for good -- a session limit, full storage, a paused or suspended
        /// project, a refused stream -- so reconnecting would only be refused or loop; everything
        /// else (going away, abnormal closure) is treated as a lost connection and reconnects.
        /// </summary>
        private void OnServerClosed(WebSocketCloseStatus? status, string description)
        {
            if (status == WebSocketCloseStatus.PolicyViolation || status == WebSocketCloseStatus.ProtocolError)
            {
                string reason = string.IsNullOrEmpty(description) ? status.ToString() : description;
                MarkTerminal($"the server ended this recording ({status}): {reason}");
                try { _socket?.Abort(); } catch (Exception) { /* best effort */ }
                return;
            }

            Debug.Log($"MoodyBluesStreamer: server closed the connection ({status?.ToString() ?? "no status"}).");
        }

        private static readonly System.Reflection.PropertyInfo HttpStatusProperty =
            typeof(ClientWebSocket).GetProperty("HttpStatusCode");

        /// <summary>
        /// The HTTP status of a refused upgrade, 0 if unknown. ClientWebSocket.HttpStatusCode exists on
        /// newer runtimes but not on every Unity scripting backend, so it is read by reflection; where
        /// it is missing the 60 s reconnect window bounds a refusal instead. No exception text is parsed.
        /// </summary>
        private static int RefusedHttpStatus(ClientWebSocket socket)
        {
            try
            {
                return HttpStatusProperty != null ? Convert.ToInt32(HttpStatusProperty.GetValue(socket)) : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>Marks the recording as over for good: one warning, state Failed, no reconnecting.</summary>
        private void MarkTerminal(string reason)
        {
            if (IsTerminal) return;
            TerminalCloseReason = reason;
            _ready = false;
            Debug.LogWarning($"MoodyBluesStreamer: {reason}. It will not reconnect; the backend keeps what it received.");
            SetState(RecordingState.Failed);
        }

        #endregion

        #region Enqueue (serialize directly into the ring buffer)

        /// <summary>
        /// Serializes the best-fit event for <paramref name="data"/> into the ring buffer and
        /// returns what was encoded. The caller must store the result's Position/Rotation/Scale as
        /// the object's new baseline -- those are the values the receiver will reconstruct, and
        /// using them instead of the true floats is what stops quantization error accumulating.
        /// </summary>
        public TransformEncodeResult EnqueueTransform(TransformData data)
        {
            Span<byte> scratch = stackalloc byte[Serializer.MaxEventSize];
            TransformEncodeResult result = TransformEventDispatcher.SerializeBestFitEvent(data.ObjectId, in data, scratch);
            if (!result.Wrote) return result; // Nothing changed; caller should have already gated on this.
            WriteToAccumulator(scratch.Slice(0, result.BytesWritten));
            return result;
        }

        public void EnqueueTimeStamp(double timeSeconds)
        {
            Span<byte> scratch = stackalloc byte[Serializer.TimeStampSize];
            Serializer.SerializeTimeStamp(timeSeconds, scratch);
            WriteToAccumulator(scratch);
        }

        /// <summary>
        /// Lifecycle events can be triggered from anywhere (not just the capture tick), so unlike
        /// per-tick transform deltas they can't assume a nearby TimeStamp is still accurate -- each
        /// EnqueueXxx lifecycle method stamps its own current time immediately before its event.
        /// The start-of-recording snapshot passes stampTime: false, because it writes one TimeStamp
        /// for the whole batch.
        /// </summary>
        private void EnqueueTimeStampForLifecycleEvent(bool stampTime)
        {
            if (stampTime) EnqueueTimeStamp(Time.timeAsDouble);
        }

        public void EnqueueShowObject(ushort objectId, bool stampTime = true)
        {
            EnqueueTimeStampForLifecycleEvent(stampTime);
            Span<byte> scratch = stackalloc byte[Serializer.ShowObjectSize];
            Serializer.SerializeShowObject(objectId, scratch);
            WriteToAccumulator(scratch);
        }

        public void EnqueueHideObject(ushort objectId, bool stampTime = true)
        {
            EnqueueTimeStampForLifecycleEvent(stampTime);
            Span<byte> scratch = stackalloc byte[Serializer.HideObjectSize];
            Serializer.SerializeHideObject(objectId, scratch);
            WriteToAccumulator(scratch);
        }

        public void EnqueueDeleteObject(ushort objectId, bool stampTime = true)
        {
            EnqueueTimeStampForLifecycleEvent(stampTime);
            Span<byte> scratch = stackalloc byte[Serializer.DeleteObjectSize];
            Serializer.SerializeDeleteObject(objectId, scratch);
            WriteToAccumulator(scratch);
        }

        /// <summary>
        /// Emits an InstantiateObject and returns the pose the receiver now holds, decoded from the
        /// bytes just written. The caller must store it as the object's baseline: the receiver has the
        /// quantized value, not the true float (and a clamped one when out of range, see
        /// <see cref="TransformEncodeResult.HardClamped"/>).
        /// </summary>
        public TransformEncodeResult EnqueueInstantiateObject(ushort newObjectId, ushort templateObjectId, ushort parentObjectId, Vector3 position, Quaternion rotation, Vector3 scale, bool stampTime = true)
        {
            EnqueueTimeStampForLifecycleEvent(stampTime);
            Span<byte> scratch = stackalloc byte[Serializer.InstantiateObjectSize];
            Serializer.SerializeInstantiateObject(newObjectId, templateObjectId, parentObjectId, position, rotation, scale, scratch);
            WriteToAccumulator(scratch);

            var result = new TransformEncodeResult
            {
                BytesWritten = Serializer.InstantiateObjectSize,
                HardClamped = !Serializer.FitsTruePosition(position) || !Serializer.FitsTrueScale(scale),
            };
            Serializer.TryDecodeInstantiatePose(scratch, out result.Position, out result.Rotation, out result.Scale);
            return result;
        }

        /// <summary>
        /// Emits a reparent and returns the resulting baseline. Like EnqueueTransform, the caller
        /// must store the result's Position/Rotation/Scale: this event carries an absolute local
        /// transform, so the receiver's state jumps to the quantized values written here.
        /// </summary>
        public TransformEncodeResult EnqueueReparentObject(
            ushort objectId,
            ushort newParentObjectId,
            Vector3 localPosition,
            Quaternion localRotation,
            Vector3 localScale,
            bool stampTime = true)
        {
            EnqueueTimeStampForLifecycleEvent(stampTime);

            Span<byte> scratch = stackalloc byte[Serializer.ReparentObjectSize];
            int size = Serializer.SerializeReparentObject(
                objectId, newParentObjectId, localPosition, localRotation, localScale, scratch);
            WriteToAccumulator(scratch.Slice(0, size));

            var result = new TransformEncodeResult
            {
                BytesWritten = size,
                HardClamped = !Serializer.FitsTruePosition(localPosition) || !Serializer.FitsTrueScale(localScale),
            };

            Serializer.TryApplyTransformEvent(
                scratch.Slice(0, size),
                localPosition,
                localRotation,
                localScale,
                out result.Position,
                out result.Rotation,
                out result.Scale);

            return result;
        }

        public void EnqueueKeepAlive(double timeSeconds)
        {
            EnqueueTimeStamp(timeSeconds);
            Span<byte> scratch = stackalloc byte[Serializer.KeepAliveSize];
            Serializer.SerializeKeepAlive(scratch);
            WriteToAccumulator(scratch);
        }

        public void EnqueueEndSession(Serializer.SessionEndReason reason, long deltaPromotions, long rotationWidenings, long hardClamps)
        {
            EnqueueTimeStamp(Time.timeAsDouble);
            Span<byte> scratch = stackalloc byte[Serializer.EndSessionSize];
            Serializer.SerializeEndSession(
                reason,
                Saturate(deltaPromotions),
                Saturate(rotationWidenings),
                Saturate(hardClamps),
                Saturate(_buffer.DroppedEvents),
                scratch);
            WriteToAccumulator(scratch);
        }

        private static uint Saturate(long value) =>
            value <= 0 ? 0u : value >= uint.MaxValue ? uint.MaxValue : (uint)value;

        /// <summary>
        /// Writes a developer log as one TimeStamp followed by as many 32-byte Log events as the
        /// text needs. The first event carries the level and colour; the rest carry style 0, which
        /// tells the receiver to append them to the previous log. Text is split on UTF-8 character
        /// boundaries so no event ends mid-character.
        /// </summary>
        public void EnqueueLog(LogLevel level, LogColor color, string message)
        {
            message ??= string.Empty;

            // A zero byte ends a Log event's text on the receiver, so one inside the message would
            // silently cut it short.
            if (message.IndexOf('\0') >= 0) message = message.Replace("\0", string.Empty);

            byte[] utf8 = Encoding.UTF8.GetBytes(message);
            int length = BackToCharBoundary(utf8, Math.Min(utf8.Length, MoodyBluesLog.MaxMessageBytes));

            EnqueueTimeStamp(Time.timeAsDouble);

            byte style = MoodyBluesLog.PackStyle(level, color);
            Span<byte> scratch = stackalloc byte[Serializer.LogSize];
            int offset = 0;
            do
            {
                int end = BackToCharBoundary(utf8, Math.Min(offset + Serializer.LogTextBytes, length));
                Serializer.SerializeLog(style, new ReadOnlySpan<byte>(utf8, offset, end - offset), scratch);
                WriteToAccumulator(scratch);

                style = 0; // continuation
                offset = end;
            } while (offset < length);
        }

        /// <summary>Moves <paramref name="end"/> back so it doesn't split a multi-byte UTF-8 character.</summary>
        private static int BackToCharBoundary(byte[] utf8, int end)
        {
            while (end > 0 && end < utf8.Length && (utf8[end] & 0xC0) == 0x80) end--;
            return end;
        }

        /// <summary>
        /// Buffers one event, making room if necessary. Never throws: this runs inside the capture
        /// tick, and an exception out of the buffer once it filled against a dead socket would
        /// repeat every tick for the rest of the run.
        /// </summary>
        private void WriteToAccumulator(ReadOnlySpan<byte> bytes)
        {
#if UNITY_EDITOR
            EnqueuedEvents++;
            EnqueuedBytes += bytes.Length;
#endif
            // A synchronous drain is only worth attempting when the socket can actually take it.
            if (_buffer.FreeBytes < bytes.Length + Serializer.MaxEventSize && !_sendPumpRunning && IsConnected)
            {
                // Bounded: a stalled uplink must not freeze the game. If the flush cannot make room
                // in time the socket is aborted, and TryWrite below drops the oldest events, which
                // requests the resync (OnEventsDropped).
                FlushSync(OverflowFlushTimeout);
            }

            long droppedBefore = _buffer.DroppedEvents;
            _buffer.TryWrite(bytes, Serializer.MaxEventSize);
            if (_buffer.DroppedEvents != droppedBefore) OnEventsDropped();
        }

        /// <summary>
        /// Any drop breaks the Delta* chain: the receiver's baseline for every affected object is
        /// now whatever it had before the gap. A full absolute resync is therefore requested, and
        /// the capture tick performs it once the socket is healthy again (see
        /// ConsumeResyncRequest). Without that, everything after a drop would be silently offset.
        /// </summary>
        private void OnEventsDropped()
        {
            _resyncRequested = true;

            if (!_warnedDropping)
            {
                _warnedDropping = true;
                Debug.LogWarning(
                    "MoodyBluesStreamer: the socket cannot keep up, so buffered events are being dropped. " +
                    "An absolute resync is queued so playback recovers after the gap. Reported once per " +
                    "recording; the total is in EndSession.");
            }
        }

        /// <summary>
        /// True once (and then cleared) after events were dropped or the connection was
        /// re-established. The capture tick responds by re-sending the session's state: absolute
        /// transforms for everything, plus spawns, parents, deletes and visibility, which a drop or
        /// a lost connection can lose just as well. The receiver treats all of it as idempotent.
        ///
        /// Call it only while connected: the request is consumed, and acting on it while the socket
        /// is down would lose it.
        /// </summary>
        public bool ConsumeResyncRequest()
        {
            if (!_resyncRequested) return false;
            _resyncRequested = false;
            return true;
        }

        /// <summary>Test seam: asks for a resync.</summary>
        internal void RequestResyncForTests() => _resyncRequested = true;

        #endregion

        #region Flushing

        /// <summary>
        /// Called once per capture tick. Sends only once a full packet has piled up, letting
        /// several ticks' worth of small events coalesce into one right-sized WebSocket message
        /// instead of one tiny message per tick.
        /// </summary>
        public void FlushIfFull()
        {
            if (_buffer.ReadableBytes < PacketSize) return;
            PumpSendsAsync();
        }

        /// <summary>
        /// Sends whatever is buffered, however little. Called on the maintenance tick so a crash
        /// or force-quit can only lose data since the last keepalive, rather than everything still
        /// sitting below the packet threshold.
        /// </summary>
        public void FlushTail()
        {
            if (_buffer.ReadableBytes <= 0) return;
            PumpSendsAsync();
        }

        /// <summary>
        /// The only place application data is sent. Re-entrant calls set a flag instead of
        /// starting a second pump, because ClientWebSocket forbids overlapping sends.
        /// </summary>
        private void PumpSendsAsync()
        {
            // Guards live in this non-async wrapper on purpose: an async method allocates its
            // state machine up front in Debug builds, and these early-outs are what the capture
            // tick hits every time while the socket is down or already busy.
            if (_sendPumpRunning)
            {
                _sendRequested = true;
                return;
            }

            if (!IsConnected || _shuttingDown) return;

            RunSendPump();
        }

        // async void: fire-and-forget from a MonoBehaviour callback, so everything is wrapped.
        private async void RunSendPump()
        {
            _sendPumpRunning = true;
            try
            {
                do
                {
                    _sendRequested = false;

                    while (TryPrepareNextChunk(out ReadOnlyMemory<byte> chunk))
                    {
                        if (!IsConnected || _shuttingDown) return; // finally still clears _sendPumpRunning
                        _buffer.BeginSend(chunk.Length);
                        _sendStartedUtc = DateTime.UtcNow;
                        _inFlightSend = _socket.SendAsync(chunk, WebSocketMessageType.Binary, endOfMessage: true, _socketToken).AsTask();
                        await _inFlightSend;

                        // Shutdown ran while this send was on the socket: it has already waited for
                        // the send and released the chunk, and flushed the rest itself.
                        if (_shuttingDown) return;

                        _inFlightSend = null;
                        _buffer.CompleteSend();
                    }
                } while (_sendRequested && !_shuttingDown);
            }
            catch (OperationCanceledException) { /* expected on Dispose */ }
            catch (ObjectDisposedException) { /* expected if Dispose ran mid-send */ }
            catch (Exception ex)
            {
                Debug.LogWarning($"MoodyBluesStreamer: send failed, buffering until reconnect - {ex.Message}");
            }
            finally
            {
                if (!_shuttingDown)
                {
                    _inFlightSend = null;
                    _buffer.AbandonSend(); // a failed send stays buffered; no-op after a completed one
                }
                _sendPumpRunning = false;
            }
        }

        /// <summary>
        /// Sends the buffered chunks on the calling thread, giving up after <paramref name="budget"/> in
        /// total. Returns true if everything buffered was sent (or there was nothing to send).
        ///
        /// A send that times out leaves the ClientWebSocket unusable, so it is aborted: the socket
        /// state becomes Aborted, IsConnected turns false and the reconnect logic takes over. The
        /// chunk of a send that did not complete is never released; it stays buffered and goes out
        /// again after a reconnect (a duplicate at worst, which the reconnect resync repairs).
        /// </summary>
        private bool FlushSync(TimeSpan budget)
        {
            DateTime deadline = DateTime.UtcNow + budget;

            while (TryPrepareNextChunk(out ReadOnlyMemory<byte> chunk))
            {
                if (!IsConnected) return false;

                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) return GiveUpFlush("the time budget ran out");

                Task send = null;
                try
                {
                    // Blocking is acceptable: this only runs on the rare overflow path and at
                    // shutdown, and ClientWebSocket's I/O doesn't depend on Unity's main loop.
                    send = _socket.SendAsync(chunk, WebSocketMessageType.Binary, endOfMessage: true, _socketToken).AsTask();
                    if (!send.Wait(remaining)) return GiveUpFlush("the send did not complete in time", send);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"MoodyBluesStreamer: synchronous flush failed - {ex.GetBaseException().Message}");
                    return false;
                }

                _buffer.Release(chunk.Length);
            }

            return true;
        }

        private bool GiveUpFlush(string why, Task pendingSend = null)
        {
            Debug.LogWarning(
                $"MoodyBluesStreamer: synchronous flush gave up ({why}); the connection is not draining. " +
                "Aborting it so it reconnects; unsent events stay buffered or are dropped and resynced.");
            AbortSocket();

            // Give the aborted send a moment to let go of the buffer it was reading.
            try { pendingSend?.Wait(100); } catch (Exception) { /* faulted by the abort: expected */ }
            return false;
        }

        /// <summary>Kills the socket without a close handshake. Pending operations fail; State becomes Aborted.</summary>
        private void AbortSocket()
        {
            _ready = false;
            try { _socket?.Abort(); } catch (Exception) { /* best effort */ }
        }

        /// <summary>
        /// Aborts the socket if the pump's send has been on it longer than <paramref name="limit"/>:
        /// a send that never completes would otherwise hold the connection (and, with it, the
        /// keepalive and reconnect logic) forever. The failed send keeps its bytes buffered.
        /// </summary>
        public bool AbortIfSendStalled(TimeSpan limit)
        {
            if (_inFlightSend == null || _shuttingDown || !_sendPumpRunning) return false;
            if (DateTime.UtcNow - _sendStartedUtc < limit) return false;

            Debug.LogWarning($"MoodyBluesStreamer: a send has not completed in {limit.TotalSeconds:0}s; aborting the connection so it reconnects.");
            AbortSocket();
            return true;
        }

        /// <summary>
        /// Sends the buffered tail now, blocking for at most <paramref name="bound"/>. For
        /// OnApplicationPause(true), where the OS may suspend the app before an asynchronous send
        /// finishes. Skipped while the pump has a send on the socket (it cannot be shared, and that
        /// send carries the data anyway).
        /// </summary>
        public void FlushTailBlocking(TimeSpan bound)
        {
            if (_buffer.ReadableBytes <= 0 || _sendPumpRunning || _shuttingDown || !IsConnected) return;
            FlushSync(bound);
        }

        /// <summary>Test seam: the ring buffer's size in bytes.</summary>
        internal int BufferCapacityForTests => _buffer.Capacity;

        /// <summary>Test seam: a copy of everything buffered and not yet sent, without sending or releasing it.</summary>
        internal byte[] PeekBufferedForTests()
        {
            return _buffer.TryPrepareChunk(int.MaxValue, out ReadOnlyMemory<byte> chunk) ? chunk.ToArray() : Array.Empty<byte>();
        }

        private bool TryPrepareNextChunk(out ReadOnlyMemory<byte> chunk) =>
            _buffer.TryPrepareChunk(PacketSize, out chunk);

        #endregion

        /// <summary>
        /// Flushes everything still buffered and closes the socket cleanly. Called by
        /// MoodyBluesMaintenanceSystem after it has emitted EndSession, so that event is included
        /// in the final flush rather than lost.
        /// </summary>
        public void Shutdown(TimeSpan closeTimeout)
        {
            try
            {
                // One budget for the whole shutdown (in-flight send, final flush, close handshake),
                // so a stalled uplink holds the main thread for closeTimeout in total, not per step.
                DateTime deadline = DateTime.UtcNow + closeTimeout;
                _shuttingDown = true;
                if (WaitForInFlightSend(closeTimeout))
                {
                    FlushSync(RemainingUntil(deadline));
                }

                CloseSocketBlocking("StopStreaming", RemainingUntil(deadline));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"MoodyBluesStreamer: shutdown error - {ex.Message}");
            }
            finally
            {
                SetState(RecordingState.Stopped);
            }
        }

        /// <summary>
        /// Non-blocking counterpart of <see cref="Shutdown"/>, used by
        /// MoodyBluesSessionManager.StopRecording so stopping never freezes the game. Waits for any
        /// in-flight send, sends everything still buffered, then performs the WebSocket close
        /// handshake. Returns true only if every buffered byte was sent and the server acknowledged
        /// the close; the backend acknowledges only after it has stored every earlier message.
        /// </summary>
        public async Task<bool> ShutdownAsync(TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            try
            {
                _shuttingDown = true;

                if (!await WaitForInFlightSendAsync(timeout)) return false;
                if (!await FlushAsync(deadline)) return false;
                return await CloseSocketAsync("StopRecording", deadline);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"MoodyBluesStreamer: shutdown error - {ex.GetBaseException().Message}");
                return false;
            }
            finally
            {
                SetState(RecordingState.Stopped);
            }
        }

        /// <summary>
        /// Async form of <see cref="WaitForInFlightSend"/>. Releases the in-flight chunk on the
        /// pump's behalf, because once _shuttingDown is set the pump returns without releasing it.
        /// </summary>
        private async Task<bool> WaitForInFlightSendAsync(TimeSpan timeout)
        {
            Task send = _inFlightSend;
            if (send == null) return true;

            if (await Task.WhenAny(send, Task.Delay(timeout)) != send)
            {
                Debug.LogWarning(
                    "MoodyBluesStreamer: a send was still in progress at shutdown and did not finish in time; " +
                    "the final flush (including EndSession) was skipped. The backend will mark the recording as truncated.");
                return false;
            }

            if (send.IsFaulted || send.IsCanceled)
            {
                // Not delivered, so its chunk stays buffered for FlushAsync to retry.
                _inFlightSend = null;
                _buffer.AbandonSend();
                return true;
            }

            _buffer.CompleteSend();
            _inFlightSend = null;
            return true;
        }

        private async Task<bool> FlushAsync(DateTime deadline)
        {
            while (TryPrepareNextChunk(out ReadOnlyMemory<byte> chunk))
            {
                if (!IsConnected) return false;

                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) return TimedOut("final flush");

                Task send = _socket.SendAsync(chunk, WebSocketMessageType.Binary, endOfMessage: true, _socketToken).AsTask();
                if (await Task.WhenAny(send, Task.Delay(remaining)) != send) return TimedOut("final flush");
                await send; // rethrows a failed send; ShutdownAsync reports it

                _buffer.Release(chunk.Length);
            }

            return true;
        }

        private async Task<bool> CloseSocketAsync(string reason, DateTime deadline)
        {
            if (_socket == null) return false;
            if (_socket.State != WebSocketState.Open && _socket.State != WebSocketState.CloseReceived) return false;

            TimeSpan remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return TimedOut("close handshake");

            Task close = _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, _socketToken);
            if (await Task.WhenAny(close, Task.Delay(remaining)) != close) return TimedOut("close handshake");
            await close;
            return true;
        }

        private static bool TimedOut(string step)
        {
            Debug.LogWarning(
                $"MoodyBluesStreamer: {step} timed out while stopping. The backend's inactivity timeout " +
                "will finalize the recording instead.");
            return false;
        }

        /// <summary>
        /// ClientWebSocket allows one send at a time, so the final flush must not start while the
        /// pump's send is still on the socket; that collision used to throw and lose everything
        /// still buffered, EndSession included. Blocks until the in-flight send finishes (or the
        /// timeout passes), then releases its chunk, because the pump cannot: its continuation is
        /// queued on this same main thread, which this call is blocking.
        /// Returns false if the socket is still busy, in which case the final flush is skipped.
        /// </summary>
        private bool WaitForInFlightSend(TimeSpan timeout)
        {
            Task send = _inFlightSend;
            if (send == null) return true;

            try
            {
                if (!send.Wait(timeout))
                {
                    Debug.LogWarning(
                        "MoodyBluesStreamer: a send was still in progress at shutdown and did not finish in time; " +
                        "the final flush (including EndSession) was skipped. The backend will mark the recording as truncated.");
                    return false;
                }
            }
            catch (Exception ex)
            {
                // The in-flight send failed, so its chunk was not delivered; leave it buffered and
                // let FlushSync try again (it will give up quietly if the socket is broken).
                Debug.LogWarning($"MoodyBluesStreamer: in-flight send failed at shutdown - {ex.GetBaseException().Message}");
                _inFlightSend = null;
                _buffer.AbandonSend();
                return true;
            }

            _buffer.CompleteSend();
            _inFlightSend = null;
            return true;
        }

        /// <summary>
        /// Blocks the calling (main) thread until the WebSocket close handshake completes, or until
        /// timeout elapses. Called from synchronous MonoBehaviour callbacks that can't await --
        /// without blocking here, a fire-and-forget CloseAsync would almost always be aborted by
        /// the immediate socket disposal below before the close frame reached the server, forcing
        /// the backend to fall back on its inactivity timeout instead of finalizing promptly.
        /// </summary>
        private void CloseSocketBlocking(string reason, TimeSpan timeout)
        {
            if (_socket == null) return;
            if (_socket.State != WebSocketState.Open && _socket.State != WebSocketState.CloseReceived) return;

            try
            {
                Task closeTask = _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, _socketToken);
                Task finished = Task.WhenAny(closeTask, Task.Delay(timeout)).GetAwaiter().GetResult();
                if (finished != closeTask)
                {
                    Debug.LogWarning(
                        "MoodyBluesStreamer: WebSocket close handshake timed out; forcing disposal. The " +
                        "backend's inactivity timeout will finalize the recording instead.");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"MoodyBluesStreamer: CloseAsync failed - {ex.Message}");
            }
        }

        private static TimeSpan RemainingUntil(DateTime deadlineUtc)
        {
            TimeSpan remaining = deadlineUtc - DateTime.UtcNow;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                _cts.Cancel();
            }
            catch (Exception) { /* best effort */ }

            _socket?.Dispose();
            _cts.Dispose();
            SetState(RecordingState.Stopped);
        }
    }
}
