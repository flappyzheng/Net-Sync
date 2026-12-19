#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NetSync
{
#if !UNITY_WEBGL || UNITY_EDITOR
    /// <summary>
    /// 零依赖 TCP 传输（4 字节小端长度前缀 + payload）。用于独立战斗服 / 本地联调 / 编辑器 Host 验证。
    /// 主线程 Poll 驱动，非阻塞读；适合小包、中低频状态同步（20Hz）。
    /// 联机正式环境可换 Fantasy 房间通道适配器实现同一 <see cref="INetTransport"/>。
    /// </summary>
    public sealed class TcpNetTransport : INetTransport, IClientConnectionCloser
    {
        private const int MaxMessageBytes = 8 * 1024 * 1024;

        /// <summary>客户端握手令牌（非空时作为首帧发送给服务端）。</summary>
        public string Token { get; set; } = string.Empty;

        /// <summary>服务端握手校验（可选）：首帧为令牌文本，返回非空字符串则拒绝并断开。</summary>
        public Func<string, string?>? HandshakeTokenValidator { get; set; }

        private sealed class FrameBuffer
        {
            private byte[] _buffer = new byte[4096];
            private int _length;

            public bool ProtocolError { get; private set; }

            public void Append(byte[] data, int count)
            {
                if (count <= 0) return;
                if (_length + count > _buffer.Length)
                {
                    var next = _buffer.Length;
                    while (next < _length + count) next <<= 1;
                    Array.Resize(ref _buffer, next);
                }

                Buffer.BlockCopy(data, 0, _buffer, _length, count);
                _length += count;
            }

            public bool TryRead(out byte[] payload)
            {
                payload = Array.Empty<byte>();
                if (ProtocolError) return false;
                if (_length < 4) return false;
                var size = _buffer[0] | (_buffer[1] << 8) | (_buffer[2] << 16) | (_buffer[3] << 24);
                if (size < 0 || size > MaxMessageBytes)
                {
                    ProtocolError = true;
                    return false;
                }
                if (_length < 4 + size) return false;
                payload = new byte[size];
                if (size > 0) Buffer.BlockCopy(_buffer, 4, payload, 0, size);
                var consumed = 4 + size;
                var remain = _length - consumed;
                if (remain > 0) Buffer.BlockCopy(_buffer, consumed, _buffer, 0, remain);
                _length = remain;
                return true;
            }
        }

        private sealed class ServerConnection
        {
            public int Id;
            public TcpClient Client = null!;
            public NetworkStream Stream = null!;
            public readonly FrameBuffer Buffer = new FrameBuffer();
            public readonly byte[] ReadBuffer = new byte[8192];
            public bool HandshakeDone;
        }

        private TcpListener? _listener;
        private readonly Dictionary<int, ServerConnection> _connections = new Dictionary<int, ServerConnection>();
        private readonly List<int> _disconnectBuffer = new List<int>();
        private int _nextConnectionId = 1;

        private TcpClient? _client;
        private NetworkStream? _clientStream;
        private readonly FrameBuffer _clientBuffer = new FrameBuffer();
        private readonly byte[] _clientReadBuffer = new byte[8192];

        public event Action<int>? ClientConnected;
        public event Action<int>? ClientDisconnected;
        public event Action<int, byte[]>? DataReceived;

        public bool IsServerActive => _listener != null;
        public bool IsClientActive => _client != null;
        public bool IsClientConnected => _client != null && _client.Connected;

        public void StartServer(int port)
        {
            if (_listener != null) StopServer();
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            _listener = listener;
        }

        public void StartClient(string host, int port)
        {
            if (_client != null) StopClient();
            var client = new TcpClient { NoDelay = true };
            try
            {
                var task = client.ConnectAsync(host, port);
                if (!task.Wait(3000))
                {
                    client.Close();
                    NetLog.Error($"TCP 连接超时 {host}:{port}");
                    return;
                }
            }
            catch (Exception e)
            {
                client.Close();
                NetLog.Error($"TCP 连接失败 {host}:{port}: {(e.InnerException ?? e).Message}");
                return;
            }

            _client = client;
            _clientStream = client.GetStream();

            if (!string.IsNullOrEmpty(Token))
            {
                // 首帧发送握手令牌（TCP 没有 WebSocket 那样的握手路径，用一帧承载）
                WriteFrame(_clientStream, Encoding.UTF8.GetBytes(Token), 0);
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
                try { kv.Value.Client.Close(); } catch { }
            }

            _connections.Clear();
            _disconnectBuffer.Clear();
            _nextConnectionId = 1;
        }

        private void StopClient()
        {
            if (_client == null) return;
            try { _client.Close(); } catch { }
            _client = null;
            _clientStream = null;
        }

        public void SendToClient(int connectionId, byte[] payload)
        {
            if (!_connections.TryGetValue(connectionId, out var conn) || !conn.HandshakeDone) return;
            WriteFrame(conn.Stream, payload, connectionId);
        }

        public void SendToServer(byte[] payload)
        {
            if (_clientStream == null) return;
            WriteFrame(_clientStream, payload, 0);
        }

        private void WriteFrame(NetworkStream stream, byte[] payload, int connectionId)
        {
            var frame = new byte[4 + payload.Length];
            frame[0] = (byte)payload.Length;
            frame[1] = (byte)(payload.Length >> 8);
            frame[2] = (byte)(payload.Length >> 16);
            frame[3] = (byte)(payload.Length >> 24);
            if (payload.Length > 0) Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);
            try
            {
                stream.Write(frame, 0, frame.Length);
            }
            catch (Exception e)
            {
                NetLog.Warning($"TCP 发送失败 conn={connectionId}: {e.Message}");
                RemoveConnection(connectionId);
            }
        }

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
                    NetLog.Warning("TCP accept 失败: " + e.Message);
                    break;
                }

                client.NoDelay = true;
                var conn = new ServerConnection
                {
                    Id = _nextConnectionId++,
                    Client = client,
                    Stream = client.GetStream(),
                    HandshakeDone = HandshakeTokenValidator == null,
                };
                _connections[conn.Id] = conn;
                if (conn.HandshakeDone)
                {
                    ClientConnected?.Invoke(conn.Id);
                }
            }

            _disconnectBuffer.Clear();
            foreach (var kv in _connections)
            {
                var conn = kv.Value;
                try
                {
                    var socket = conn.Client.Client;
                    while (socket.Available > 0)
                    {
                        var read = conn.Stream.Read(conn.ReadBuffer, 0, Math.Min(conn.ReadBuffer.Length, socket.Available));
                        if (read <= 0)
                        {
                            _disconnectBuffer.Add(conn.Id);
                            break;
                        }

                        conn.Buffer.Append(conn.ReadBuffer, read);
                        while (conn.Buffer.TryRead(out var payload))
                        {
                            if (!conn.HandshakeDone)
                            {
                                // 首帧是握手令牌
                                var token = Encoding.UTF8.GetString(payload);
                                string? rejectReason;
                                try
                                {
                                    rejectReason = HandshakeTokenValidator?.Invoke(token);
                                }
                                catch (Exception e)
                                {
                                    rejectReason = "validator error: " + e.Message;
                                }

                                if (!string.IsNullOrEmpty(rejectReason))
                                {
                                    NetLog.Warning($"TCP 握手被拒绝 conn={conn.Id}: {rejectReason}");
                                    _disconnectBuffer.Add(conn.Id);
                                    break;
                                }

                                conn.HandshakeDone = true;
                                ClientConnected?.Invoke(conn.Id);
                                if (!_connections.ContainsKey(conn.Id)) break;
                                continue;
                            }

                            DataReceived?.Invoke(conn.Id, payload);
                            if (!_connections.ContainsKey(conn.Id)) break;
                        }

                        if (conn.Buffer.ProtocolError)
                        {
                            NetLog.Warning($"TCP 帧长度非法 conn={conn.Id}，断开连接");
                            _disconnectBuffer.Add(conn.Id);
                            break;
                        }
                    }

                    if (_connections.ContainsKey(conn.Id) && socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0)
                    {
                        _disconnectBuffer.Add(conn.Id);
                    }
                }
                catch (Exception)
                {
                    _disconnectBuffer.Add(conn.Id);
                }
            }

            for (var i = 0; i < _disconnectBuffer.Count; i++)
            {
                RemoveConnection(_disconnectBuffer[i]);
            }
        }

        private void RemoveConnection(int connectionId)
        {
            if (!_connections.TryGetValue(connectionId, out var conn)) return;
            _connections.Remove(connectionId);
            try { conn.Client.Close(); } catch { }
            ClientDisconnected?.Invoke(connectionId);
        }

        private void PollClient()
        {
            if (_client == null || _clientStream == null) return;
            try
            {
                var socket = _client.Client;
                while (socket.Available > 0)
                {
                    var read = _clientStream.Read(_clientReadBuffer, 0, Math.Min(_clientReadBuffer.Length, socket.Available));
                    if (read <= 0) break;
                    _clientBuffer.Append(_clientReadBuffer, read);
                    while (_clientBuffer.TryRead(out var payload))
                    {
                        DataReceived?.Invoke(0, payload);
                    }

                    if (_clientBuffer.ProtocolError)
                    {
                        NetLog.Warning("TCP 客户端收到非法帧长度，断开连接");
                        StopClient();
                        ClientDisconnected?.Invoke(0);
                        return;
                    }
                }

                if (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0)
                {
                    StopClient();
                    ClientDisconnected?.Invoke(0);
                }
            }
            catch (Exception)
            {
                StopClient();
                ClientDisconnected?.Invoke(0);
            }
        }
    }
#else
    /// <summary>WebGL 无法使用裸 TCP Socket；联机请使用 Fantasy WebSocket 房间通道适配器。</summary>
    public sealed class TcpNetTransport : INetTransport
    {
        public string Token { get; set; } = string.Empty;

        public Func<string, string?>? HandshakeTokenValidator { get; set; }

        public event Action<int>? ClientConnected;
        public event Action<int>? ClientDisconnected;
        public event Action<int, byte[]>? DataReceived;

        public bool IsServerActive => false;
        public bool IsClientActive => false;
        public bool IsClientConnected => false;

        public void StartServer(int port) => throw new NotSupportedException("WebGL 不支持 TcpNetTransport，请使用 Fantasy 通道");

        public void StartClient(string host, int port) => throw new NotSupportedException("WebGL 不支持 TcpNetTransport，请使用 Fantasy 通道");

        public void Stop() { }

        public void SendToClient(int connectionId, byte[] payload) { }

        public void SendToServer(byte[] payload) { }

        public void Poll() { }
    }
#endif
}
