using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace MoodyBlues.Tests.PlayMode
{
    /// <summary>
    /// A minimal WebSocket server on the loopback interface, standing in for the backend: it records the
    /// binary messages of each connection and can close or kill a connection on demand.
    /// </summary>
    public sealed class LoopbackServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly object _lock = new object();
        private readonly List<WebSocket> _sockets = new List<WebSocket>();
        private readonly List<List<byte[]>> _messages = new List<List<byte[]>>();

        public Uri Uri { get; }

        /// <summary>When set, a new connection is closed with this status straight after it is accepted.</summary>
        public WebSocketCloseStatus? CloseOnAccept;
        public string CloseOnAcceptReason = "";

        public LoopbackServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Uri = new Uri($"ws://127.0.0.1:{port}/stream");
            _ = AcceptLoopAsync();
        }

        public int Connections { get { lock (_lock) return _sockets.Count; } }

        public List<byte[]> MessagesOf(int connection)
        {
            lock (_lock) return new List<byte[]>(_messages[connection]);
        }

        /// <summary>Kills the TCP connection without a close handshake.</summary>
        public void Kill(int connection)
        {
            WebSocket socket;
            lock (_lock) socket = _sockets[connection];
            socket.Abort();
        }

        public async Task CloseAsync(int connection, WebSocketCloseStatus status, string reason)
        {
            WebSocket socket;
            lock (_lock) socket = _sockets[connection];
            await socket.CloseOutputAsync(status, reason, CancellationToken.None);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch (Exception) { return; }

                _ = HandshakeAsync(client);
            }
        }

        private async Task HandshakeAsync(TcpClient client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                var request = new System.Text.StringBuilder();
                var one = new byte[1];
                while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (await stream.ReadAsync(one, 0, 1) == 0) return;
                    request.Append((char)one[0]);
                }

                string key = null;
                foreach (string line in request.ToString().Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)) key = line.Substring(18).Trim();
                }
                if (key == null) return;

                string accept;
                using (var sha1 = System.Security.Cryptography.SHA1.Create())
                {
                    accept = Convert.ToBase64String(sha1.ComputeHash(System.Text.Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                }

                byte[] response = System.Text.Encoding.ASCII.GetBytes(
                    "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n");
                await stream.WriteAsync(response, 0, response.Length);

                WebSocket socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(30));
                int index;
                lock (_lock)
                {
                    index = _sockets.Count;
                    _sockets.Add(socket);
                    _messages.Add(new List<byte[]>());
                }

                await ServeAsync(socket, index);
            }
            catch (Exception) { /* connection ended */ }
        }

        private async Task ServeAsync(WebSocket socket, int index)
        {
            try
            {
                if (CloseOnAccept.HasValue)
                {
                    await socket.CloseOutputAsync(CloseOnAccept.Value, CloseOnAcceptReason, CancellationToken.None);
                }

                var buffer = new byte[16 * 1024];
                var message = new System.IO.MemoryStream();
                while (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseSent)
                {
                    WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), _cts.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        // Answer the client's close, so its CloseAsync completes.
                        if (socket.State == WebSocketState.CloseReceived)
                        {
                            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", _cts.Token);
                        }
                        break;
                    }
                    message.Write(buffer, 0, result.Count);
                    if (!result.EndOfMessage) continue;
                    lock (_lock) _messages[index].Add(message.ToArray());
                    message.SetLength(0);
                }
            }
            catch (Exception) { /* connection ended */ }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch (Exception) { }
            lock (_lock)
            {
                foreach (WebSocket s in _sockets) s.Abort();
            }
        }
    }
}
