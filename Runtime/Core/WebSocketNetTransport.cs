#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace NetSync
{
#if !UNITY_WEBGL || UNITY_EDITOR
    /// <summary>
    /// 零依赖 WebSocket（RFC 6455）传输：客户端/服务端同一份实现，直接跑在 TCP 之上。
    /// - 二进制帧承载 NetSync 消息（与服务端/网关/反向代理的 WebSocket 基础设施兼容）；
    /// - 明文 ws://；需要 wss:// 时由 Nginx/LB 终止 TLS 后转发到本传输（与现有网关部署一致）；
    /// - 主线程 Poll 驱动，非阻塞，无后台线程；
    /// - WebGL 平台不支持裸 Socket，请用 Fantasy 房间通道适配器（INetTransport）接入。
    /// </summary>
    public sealed class WebSocketNetTransport : INetTransport, IClientConnectionCloser
    {
        private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        private const int MaxMessageBytes = 8 * 1024 * 1024;

        private sealed class ByteQueue
        {
            private byte[] _buffer = new byte[4096];
            private int _length;

            public int Length => _length;

            public byte Get(int index) => _buffer[index];

            public void Append(byte[] data, int offset, int count)
            {
                if (count <= 0) return;
                if (_length + count > _buffer.Length)
                {
                    var next = _buffer.Length;
                    while (next < _length + count) next <<= 1;
                    Array.Resize(ref _buffer, next);
                }

                Buffer.BlockCopy(data, offset, _buffer, _length, count);
                _length += count;
            }

            public byte[] Slice(int offset, int count)
            {
                var result = new byte[count];
                if (count > 0) Buffer.BlockCopy(_buffer, offset, result, 0, count);
                return result;
            }

            public void Consume(int count)
            {
                if (count <= 0) return;
                if (count >= _length)
                {
                    _length = 0;
                    return;
                }

                Buffer.BlockCopy(_buffer, count, _buffer, 0, _length - count);
                _length -= count;
            }

            public void Clear()
            {
                _length = 0;
            }
        }

        private sealed class WsConnection
        {
            public int Id;
            public TcpClient Client = null!;
            public Stream Stream = null!;
            public readonly ByteQueue Queue = new ByteQueue();
            public readonly ByteQueue Fragments = new ByteQueue();
            public readonly byte[] ReadBuffer = new byte[8192];
            public bool HandshakeDone;
            public bool IsClientSide;
            public byte FragmentOpcode;
            public string? ClientKey;
        }

        private TcpListener? _listener;
        private readonly Dictionary<int, WsConnection> _connections = new Dictionary<int, WsConnection>();
        private readonly List<int> _disconnects = new List<int>();
        private int _nextConnectionId = 1;

        private WsConnection? _clientConnection;
        private readonly byte[] _clientReadBuffer = new byte[8192];

        public event Action<int>? ClientConnected;
        public event Action<int>? ClientDisconnected;
        public event Action<int, byte[]>? DataReceived;

        /// <summary>客户端握手路径，默认 "/"（可带查询串，如 "/?ticket=..."）。</summary>
        public string Path { get; set; } = "/";

        /// <summary>
        /// 服务端握手路径校验（可选）：参数是请求行里的请求目标（路径 + 查询串，如 "/?ticket=..."）。
        /// 返回 null/空串放行；返回非空字符串则回 401 并拒绝连接，字符串作为拒绝原因。
        /// 用于专用服 / 网关在 WebSocket 握手阶段校验票据或令牌。
        /// </summary>
        public Func<string, string?>? HandshakePathValidator { get; set; }

        public bool IsServerActive => _listener != null;

        public bool IsClientActive => _clientConnection != null;

        public bool IsClientConnected => _clientConnection != null && _clientConnection.HandshakeDone && _clientConnection.Client.Connected;

        // ---------------- 启动 / 停止 ----------------

        public void StartServer(int port)
        {
            if (_listener != null) StopServer();
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            _listener = listener;
        }

        public void StartClient(string host, int port)
        {
            if (_clientConnection != null) StopClient();

            var client = new TcpClient { NoDelay = true };
            Stream? stream = null;
            try
            {
                var task = client.ConnectAsync(host, port);
                if (!task.Wait(3000))
                {
                    client.Close();
                    NetLog.Error($"WebSocket 连接超时 {host}:{port}");
                    return;
                }

                stream = client.GetStream();
                var keyBytes = new byte[16];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(keyBytes);
                var key = Convert.ToBase64String(keyBytes);
                var path = string.IsNullOrEmpty(Path) ? "/" : Path;
                var hostHeader = port == 80 || port == 443 ? host : host + ":" + port;
                var request = "GET " + path + " HTTP/1.1\r\n"
                              + "Host: " + hostHeader + "\r\n"
                              + "Upgrade: websocket\r\n"
                              + "Connection: Upgrade\r\n"
                              + "Sec-WebSocket-Key: " + key + "\r\n"
                              + "Sec-WebSocket-Version: 13\r\n\r\n";
                var requestBytes = Encoding.ASCII.GetBytes(request);
                stream.Write(requestBytes, 0, requestBytes.Length);

                // 握手响应在 Poll 中处理：服务器侧同样由 Poll 驱动，避免主线程双向等待
                _clientConnection = new WsConnection
                {
                    Id = 0,
                    Client = client,
                    Stream = stream,
                    HandshakeDone = false,
                    IsClientSide = true,
                    ClientKey = key,
                };
            }
            catch (Exception e)
            {
                try { stream?.Dispose(); } catch { }
                try { client.Close(); } catch { }
                NetLog.Error($"WebSocket 连接失败 {host}:{port}: {(e.InnerException ?? e).Message}");
            }
        }

        public void DisconnectClient(int connectionId)
        {
            if (!_connections.TryGetValue(connectionId, out var conn)) return;
            _connections.Remove(connectionId);
            try { conn.Stream.Dispose(); } catch { }
            try { conn.Client.Close(); } catch { }
        }

        public void Stop()
        {
            StopServer();
            StopClient();
        }

        private void StopServer()
        {
            if (_listener != null)
            {
                try { _listener.Stop(); } catch { }
                _listener = null;
            }

            foreach (var kv in _connections)
            {
                try { kv.Value.Stream.Dispose(); } catch { }
                try { kv.Value.Client.Close(); } catch { }
            }

            _connections.Clear();
            _disconnects.Clear();
            _nextConnectionId = 1;
        }

        private void StopClient()
        {
            if (_clientConnection == null) return;
            try { _clientConnection.Stream.Dispose(); } catch { }
            try { _clientConnection.Client.Close(); } catch { }
            _clientConnection = null;
        }

        // ---------------- 发送 ----------------

        public void SendToClient(int connectionId, byte[] payload)
        {
            if (!_connections.TryGetValue(connectionId, out var conn)) return;
            try
            {
                WriteFrame(conn.Stream, 0x2, payload, payload.Length, mask: false);
            }
            catch (Exception e)
            {
                NetLog.Warning($"WebSocket 发送失败 conn={connectionId}: {e.Message}");
                Disconnect(conn);
            }
        }

        public void SendToServer(byte[] payload)
        {
            var conn = _clientConnection;
            if (conn == null || !conn.HandshakeDone) return;
            try
            {
                WriteFrame(conn.Stream, 0x2, payload, payload.Length, mask: true);
            }
            catch (Exception e)
            {
                NetLog.Warning($"WebSocket 客户端发送失败: {e.Message}");
                DisconnectClient();
            }
        }

        private static void WriteFrame(Stream stream, byte opcode, byte[] payload, int payloadLength, bool mask)
        {
            var headerLength = 2;
            if (payloadLength > 125) headerLength += payloadLength <= 65535 ? 2 : 8;
            if (mask) headerLength += 4;

            var frame = new byte[headerLength + payloadLength];
            frame[0] = (byte)(0x80 | (opcode & 0x0F));
            var pos = 2;
            if (payloadLength <= 125)
            {
                frame[1] = (byte)((mask ? 0x80 : 0) | payloadLength);
            }
            else if (payloadLength <= 65535)
            {
                frame[1] = (byte)((mask ? 0x80 : 0) | 126);
                frame[2] = (byte)(payloadLength >> 8);
                frame[3] = (byte)payloadLength;
                pos = 4;
            }
            else
            {
                frame[1] = (byte)((mask ? 0x80 : 0) | 127);
                long len = payloadLength;
                for (var i = 0; i < 8; i++) frame[2 + i] = (byte)(len >> (56 - i * 8));
                pos = 10;
            }

            if (mask)
            {
                var maskKey = new byte[4];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(maskKey);
                frame[pos] = maskKey[0];
                frame[pos + 1] = maskKey[1];
                frame[pos + 2] = maskKey[2];
                frame[pos + 3] = maskKey[3];
                pos += 4;
                for (var i = 0; i < payloadLength; i++)
                {
                    frame[pos + i] = (byte)(payload[i] ^ maskKey[i & 3]);
                }
            }
            else if (payloadLength > 0)
            {
                Buffer.BlockCopy(payload, 0, frame, pos, payloadLength);
            }

            stream.Write(frame, 0, frame.Length);
        }

        // ---------------- Poll ----------------

        public void Poll()
        {
            PollServer();
            PollClient();
        }

        private void PollServer()
        {
            if (_listener == null) return;

            while (_listener.Pending())
            {
                TcpClient client;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (Exception e)
                {
                    NetLog.Warning("WebSocket accept 失败: " + e.Message);
                    break;
                }

                client.NoDelay = true;
                var conn = new WsConnection
                {
                    Id = _nextConnectionId++,
                    Client = client,
                    Stream = client.GetStream(),
                };
                _connections[conn.Id] = conn;
                // 注意：ClientConnected 在 HTTP 101 握手完成后才触发
            }

            _disconnects.Clear();
            foreach (var kv in _connections)
            {
                PollConnection(kv.Value);
            }

            for (var i = 0; i < _disconnects.Count; i++)
            {
                DisconnectConnection(_disconnects[i]);
            }
        }

        private void PollConnection(WsConnection conn)
        {
            try
            {
                var socket = conn.Client.Client;
                while (HasReadableData(conn))
                {
                    var read = conn.Stream.Read(conn.ReadBuffer, 0, conn.ReadBuffer.Length);
                    if (read <= 0)
                    {
                        _disconnects.Add(conn.Id);
                        return;
                    }

                    conn.Queue.Append(conn.ReadBuffer, 0, read);
                }

                if (!conn.HandshakeDone && !CompleteServerHandshake(conn))
                {
                    if (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0) _disconnects.Add(conn.Id);
                    return;
                }

                ProcessFrames(conn);

                if (!_connections.ContainsKey(conn.Id)) return;
                if (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0) _disconnects.Add(conn.Id);
            }
            catch (Exception)
            {
                _disconnects.Add(conn.Id);
            }
        }

        private void DisconnectConnection(int connectionId)
        {
            if (!_connections.TryGetValue(connectionId, out var conn)) return;
            _connections.Remove(connectionId);
            try { conn.Stream.Dispose(); } catch { }
            try { conn.Client.Close(); } catch { }
            ClientDisconnected?.Invoke(connectionId);
        }

        private void Disconnect(WsConnection conn)
        {
            if (conn.IsClientSide)
            {
                DisconnectClient();
                return;
            }

            if (!_connections.ContainsKey(conn.Id)) return;
            try { conn.Stream.Dispose(); } catch { }
            try { conn.Client.Close(); } catch { }
            _connections.Remove(conn.Id);
            ClientDisconnected?.Invoke(conn.Id);
        }

        private void DisconnectClient()
        {
            if (_clientConnection == null) return;
            var conn = _clientConnection;
            _clientConnection = null;
            try { conn.Stream.Dispose(); } catch { }
            try { conn.Client.Close(); } catch { }
            ClientDisconnected?.Invoke(0);
        }

        private void PollClient()
        {
            var conn = _clientConnection;
            if (conn == null) return;
            try
            {
                var socket = conn.Client.Client;
                while (HasReadableData(conn))
                {
                    var read = conn.Stream.Read(conn.ReadBuffer, 0, conn.ReadBuffer.Length);
                    if (read <= 0)
                    {
                        DisconnectClient();
                        return;
                    }

                    conn.Queue.Append(conn.ReadBuffer, 0, read);
                }

                if (!conn.HandshakeDone)
                {
                    if (!TryCompleteClientHandshake(conn))
                    {
                        if (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0) DisconnectClient();
                        return;
                    }
                }

                ProcessFrames(conn);

                if (_clientConnection == null) return;
                if (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0)
                {
                    DisconnectClient();
                }
            }
            catch (Exception)
            {
                DisconnectClient();
            }
        }

        private static bool HasReadableData(WsConnection conn)
        {
            return conn.Client.Client.Available > 0;
        }

        private bool TryCompleteClientHandshake(WsConnection conn)
        {
            var queue = conn.Queue;
            var headerEnd = -1;
            for (var i = 0; i + 3 < queue.Length; i++)
            {
                if (queue.Get(i) == (byte)'\r' && queue.Get(i + 1) == (byte)'\n'
                    && queue.Get(i + 2) == (byte)'\r' && queue.Get(i + 3) == (byte)'\n')
                {
                    headerEnd = i + 4;
                    break;
                }
            }

            if (headerEnd < 0)
            {
                if (queue.Length > 16384)
                {
                    NetLog.Error("WebSocket 握手响应过大");
                    DisconnectClient();
                }

                return false;
            }

            var headerBytes = queue.Slice(0, headerEnd);
            queue.Consume(headerEnd);
            var response = Encoding.ASCII.GetString(headerBytes);
            var expectedAccept = ComputeAccept(conn.ClientKey ?? string.Empty);
            if (response.IndexOf(" 101 ", StringComparison.Ordinal) < 0
                || response.IndexOf(expectedAccept, StringComparison.OrdinalIgnoreCase) < 0)
            {
                NetLog.Error("WebSocket 客户端握手失败: " + response.Split('\n')[0].Trim());
                DisconnectClient();
                return false;
            }

            conn.HandshakeDone = true;
            return true;
        }

        // ---------------- 握手 ----------------

        private bool CompleteServerHandshake(WsConnection conn)
        {
            if (conn.Queue.Length < 4) return false;
            var length = conn.Queue.Length;
            var headerEnd = -1;
            for (var i = 0; i + 3 < length; i++)
            {
                if (conn.Queue.Get(i) == (byte)'\r' && conn.Queue.Get(i + 1) == (byte)'\n'
                    && conn.Queue.Get(i + 2) == (byte)'\r' && conn.Queue.Get(i + 3) == (byte)'\n')
                {
                    headerEnd = i + 4;
                    break;
                }
            }

            if (headerEnd < 0)
            {
                if (conn.Queue.Length > 16384) conn.Queue.Clear();
                return false;
            }

            var headerBytes = conn.Queue.Slice(0, headerEnd);
            conn.Queue.Consume(headerEnd);
            var headerText = Encoding.ASCII.GetString(headerBytes);

            string? key = null;
            var lines = headerText.Split('\n');
            for (var i = 1; i < lines.Length; i++)
            {
                var line = lines[i].Trim('\r');
                if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                {
                    key = line.Substring("Sec-WebSocket-Key:".Length).Trim();
                }
            }

            if (string.IsNullOrEmpty(key))
            {
                var bad = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
                try { conn.Stream.Write(bad, 0, bad.Length); } catch { }
                _disconnects.Add(conn.Id);
                return true;
            }

            var validator = HandshakePathValidator;
            if (validator != null)
            {
                var requestTarget = "/";
                var lineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
                var firstLine = lineEnd > 0 ? headerText.Substring(0, lineEnd) : headerText;
                var firstParts = firstLine.Split(' ');
                if (firstParts.Length >= 2 && firstParts[0].StartsWith("GET", StringComparison.OrdinalIgnoreCase))
                {
                    requestTarget = firstParts[1];
                }

                string? rejectReason;
                try
                {
                    rejectReason = validator(requestTarget);
                }
                catch (Exception e)
                {
                    rejectReason = "validator error: " + e.Message;
                }

                if (!string.IsNullOrEmpty(rejectReason))
                {
                    var rejectBody = Encoding.UTF8.GetBytes(rejectReason);
                    var rejectHeader = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 401 Unauthorized\r\nConnection: close\r\nContent-Type: text/plain; charset=utf-8\r\n" +
                        "Content-Length: " + rejectBody.Length + "\r\n\r\n");
                    try
                    {
                        conn.Stream.Write(rejectHeader, 0, rejectHeader.Length);
                        conn.Stream.Write(rejectBody, 0, rejectBody.Length);
                    }
                    catch
                    {
                        // 客户端已断开，按拒绝处理即可
                    }

                    NetLog.Warning($"WebSocket 握手被拒绝 conn={conn.Id} target={requestTarget}: {rejectReason}");
                    _disconnects.Add(conn.Id);
                    return true;
                }
            }

            var accept = ComputeAccept(key!);
            var response = "HTTP/1.1 101 Switching Protocols\r\n"
                           + "Upgrade: websocket\r\n"
                           + "Connection: Upgrade\r\n"
                           + "Sec-WebSocket-Accept: " + accept + "\r\n\r\n";
            var responseBytes = Encoding.ASCII.GetBytes(response);
            conn.Stream.Write(responseBytes, 0, responseBytes.Length);
            conn.HandshakeDone = true;
            ClientConnected?.Invoke(conn.Id);
            return true;
        }

        private static string ComputeAccept(string key)
        {
            using (var sha1 = SHA1.Create())
            {
                var bytes = Encoding.ASCII.GetBytes(key + WebSocketGuid);
                return Convert.ToBase64String(sha1.ComputeHash(bytes));
            }
        }

        // ---------------- 帧解析 ----------------

        private void ProcessFrames(WsConnection conn)
        {
            while (true)
            {
                var queue = conn.Queue;
                if (queue.Length < 2) return;

                var b0 = queue.Get(0);
                var b1 = queue.Get(1);
                var fin = (b0 & 0x80) != 0;
                var opcode = (byte)(b0 & 0x0F);
                var masked = (b1 & 0x80) != 0;
                long payloadLength = b1 & 0x7F;
                var pos = 2;

                if (payloadLength == 126)
                {
                    if (queue.Length < 4) return;
                    payloadLength = (queue.Get(2) << 8) | queue.Get(3);
                    pos = 4;
                }
                else if (payloadLength == 127)
                {
                    if (queue.Length < 10) return;
                    payloadLength = 0;
                    for (var i = 0; i < 8; i++)
                    {
                        payloadLength = (payloadLength << 8) | queue.Get(2 + i);
                    }

                    pos = 10;
                }

                if (payloadLength < 0 || payloadLength > MaxMessageBytes)
                {
                    CloseConnection(conn);
                    return;
                }

                byte[]? maskKey = null;
                if (masked)
                {
                    if (queue.Length < pos + 4) return;
                    maskKey = new[] { queue.Get(pos), queue.Get(pos + 1), queue.Get(pos + 2), queue.Get(pos + 3) };
                    pos += 4;
                }

                if ((long)queue.Length < pos + payloadLength) return;

                var payload = queue.Slice(pos, (int)payloadLength);
                if (masked && maskKey != null)
                {
                    for (var i = 0; i < payload.Length; i++) payload[i] ^= maskKey[i & 3];
                }

                queue.Consume(pos + (int)payloadLength);

                switch (opcode)
                {
                    case 0x8: // close
                        CloseConnection(conn);
                        return;

                    case 0x9: // ping → pong
                        try { WriteFrame(conn.Stream, 0xA, payload, payload.Length, conn.IsClientSide); } catch { }
                        continue;

                    case 0xA: // pong
                        continue;

                    case 0x1:
                    case 0x2:
                        if (fin)
                        {
                            Deliver(conn, payload);
                        }
                        else
                        {
                            conn.Fragments.Clear();
                            conn.Fragments.Append(payload, 0, payload.Length);
                            conn.FragmentOpcode = opcode;
                        }

                        break;

                    case 0x0: // continuation
                        if (conn.FragmentOpcode == 0) break;
                        if (conn.Fragments.Length + payload.Length > MaxMessageBytes)
                        {
                            CloseConnection(conn);
                            return;
                        }

                        conn.Fragments.Append(payload, 0, payload.Length);
                        if (!fin) break;
                        var complete = conn.Fragments.Slice(0, conn.Fragments.Length);
                        conn.Fragments.Clear();
                        conn.FragmentOpcode = 0;
                        Deliver(conn, complete);
                        break;
                }
            }
        }

        private void Deliver(WsConnection conn, byte[] message)
        {
            if (conn.IsClientSide)
            {
                DataReceived?.Invoke(0, message);
            }
            else
            {
                DataReceived?.Invoke(conn.Id, message);
            }
        }

        private void CloseConnection(WsConnection conn)
        {
            try
            {
                WriteFrame(conn.Stream, 0x8, Array.Empty<byte>(), 0, conn.IsClientSide);
            }
            catch
            {
                // ignore
            }

            if (conn.IsClientSide) DisconnectClient();
            else Disconnect(conn);
        }
    }
#else
    using System.Runtime.InteropServices;
    using AOT;

    /// <summary>
    /// WebGL 版 WebSocket 传输：桥接浏览器 WebSocket（Runtime/Plugins/WebGL/NetSyncWebSocket.jslib，参考 Fantasy WebGL 桥接）。
    /// 浏览器不能监听端口（仅客户端）；可直接连原生 <c>WebSocketNetTransport</c> 服务端 / Fantasy Gate：
    /// <c>ws://host:port/路径?ticket=...</c>，https 页面需 <c>wss://</c>（由 Nginx/LB 终止 TLS；此时 <see cref="Path"/> 可直接写完整 wss 地址）。
    /// 浏览器事件按 FIFO 入队、统一在 <see cref="Poll"/> 里派发，业务回调与原生传输一样发生在 NetWorld.Tick 内。
    /// </summary>
    public sealed class WebSocketNetTransport : INetTransport
    {
        private delegate void OpenCallback(int socketId);
        private delegate void MessageCallback(int socketId, IntPtr data, int length);
        private delegate void CloseCallback(int socketId, int code);

        [DllImport("__Internal")]
        private static extern void NetSyncWebSocketInit(OpenCallback onOpen, MessageCallback onMessage, CloseCallback onClose);

        [DllImport("__Internal")]
        private static extern int NetSyncWebSocketConnect(string url);

        [DllImport("__Internal")]
        private static extern int NetSyncWebSocketSend(int socketId, byte[] data, int length);

        [DllImport("__Internal")]
        private static extern void NetSyncWebSocketClose(int socketId);

        private static bool _initialized;
        private static readonly Dictionary<int, WebSocketNetTransport> Instances = new Dictionary<int, WebSocketNetTransport>();

        private readonly Queue<Action> _events = new Queue<Action>();
        private int _socketId;
        private bool _connecting;
        private bool _connected;

        public event Action<int>? ClientConnected;
        public event Action<int>? ClientDisconnected;
        public event Action<int, byte[]>? DataReceived;

        /// <summary>客户端握手路径（默认 "/"，可带查询串）；也可以是完整 ws:// 或 wss:// 地址。</summary>
        public string Path { get; set; } = "/";

        /// <summary>WebGL 端作为客户端不使用该属性（保留与原生传输相同的 API）。</summary>
        public Func<string, string?>? HandshakePathValidator { get; set; }

        public bool IsServerActive => false;

        public bool IsClientActive => _socketId != 0;

        public bool IsClientConnected => _socketId != 0 && _connected;

        public void StartServer(int port) => throw new NotSupportedException("WebGL 不能作为 WebSocket 服务端；请使用原生服务端或 Fantasy Gate");

        public void StartClient(string host, int port)
        {
            StopTransport();
            EnsureInitialized();

            var url = BuildUrl(host, port);
            var socketId = NetSyncWebSocketConnect(url);
            if (socketId <= 0)
            {
                NetLog.Error($"WebGL WebSocket 创建失败: {url}（https 页面只能连 wss://）");
                return;
            }

            _socketId = socketId;
            _connecting = true;
            _connected = false;
            Instances[socketId] = this;
        }

        private string BuildUrl(string host, int port)
        {
            var path = string.IsNullOrEmpty(Path) ? "/" : Path;
            if (path.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }

            if (path[0] != '/') path = "/" + path;
            return "ws://" + host + ":" + port + path;
        }

        public void Stop()
        {
            StopTransport();
            _events.Clear();
        }

        private void StopTransport()
        {
            var socketId = _socketId;
            _socketId = 0;
            _connecting = false;
            _connected = false;
            if (socketId == 0) return;

            Instances.Remove(socketId);
            try { NetSyncWebSocketClose(socketId); } catch { }
        }

        public void SendToClient(int connectionId, byte[] payload) { }

        public void SendToServer(byte[] payload)
        {
            if (_socketId == 0 || !_connected || payload == null) return;
            if (NetSyncWebSocketSend(_socketId, payload, payload.Length) != 0)
            {
                NetLog.Warning("WebGL WebSocket 发送失败：连接已关闭");
                HandleRemoteClose(_socketId, 1006);
            }
        }

        public void Poll()
        {
            while (_events.Count > 0)
            {
                var action = _events.Dequeue();
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    NetLog.Error("WebGL WebSocket 事件回调异常: " + e.Message);
                }
            }
        }

        private static void EnsureInitialized()
        {
            if (_initialized) return;
            NetSyncWebSocketInit(OnOpen, OnMessage, OnClose);
            _initialized = true;
        }

        [MonoPInvokeCallback(typeof(OpenCallback))]
        private static void OnOpen(int socketId)
        {
            if (!Instances.TryGetValue(socketId, out var transport)) return;
            transport._events.Enqueue(() =>
            {
                if (transport._socketId != socketId) return;
                transport._connecting = false;
                transport._connected = true;
                transport.ClientConnected?.Invoke(0);
            });
        }

        [MonoPInvokeCallback(typeof(MessageCallback))]
        private static void OnMessage(int socketId, IntPtr data, int length)
        {
            if (!Instances.TryGetValue(socketId, out var transport)) return;
            if (length < 0)
            {
                // 浏览器只应收到二进制消息；文本消息视为协议错误
                transport._events.Enqueue(() =>
                {
                    NetLog.Warning("WebGL WebSocket 收到文本消息，仅支持二进制");
                    transport.HandleRemoteClose(socketId, 1003);
                });
                return;
            }

            if (length == 0) return;
            var payload = new byte[length];
            Marshal.Copy(data, payload, 0, length);
            transport._events.Enqueue(() =>
            {
                if (transport._socketId != socketId || !transport._connected) return;
                transport.DataReceived?.Invoke(0, payload);
            });
        }

        [MonoPInvokeCallback(typeof(CloseCallback))]
        private static void OnClose(int socketId, int code)
        {
            if (!Instances.TryGetValue(socketId, out var transport)) return;
            transport._events.Enqueue(() => transport.HandleRemoteClose(socketId, code));
        }

        private void HandleRemoteClose(int socketId, int code)
        {
            if (_socketId != socketId) return;
            var wasConnected = _connected;
            var wasConnecting = _connecting;
            StopTransport();
            if (wasConnected)
            {
                ClientDisconnected?.Invoke(0);
            }
            else if (wasConnecting)
            {
                NetLog.Error($"WebGL WebSocket 连接失败（关闭码 {code}）");
            }
        }
    }
#endif
}
