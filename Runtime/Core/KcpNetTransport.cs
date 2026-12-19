#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using KCP;

namespace NetSync
{
#if !UNITY_WEBGL || UNITY_EDITOR
    /// <summary>
    /// KCP（可靠 UDP）传输，协议与参数参考 Fantasy 的 KCP 网络层：
    /// <list type="bullet">
    /// <item>每个 UDP 包 = [1 字节 KcpHeader][4 字节小端 ChannelId][payload]；KCP 输出缓冲预留 5 字节头。</item>
    /// <item>握手：Client RequestConnection → Server WaitConfirmConnection → Client ConfirmConnection → Server ConfirmConnection；
    /// ChannelId 冲突回 RepeatChannelId 让客户端换 id 重试；Disconnect 断开。</item>
    /// <item>KCP 参数：MTU 470、nodelay(1,5,2,1)、sndwnd 8192、rcvwnd 65535、minrto 30ms（同 Fantasy KCPSettings）。</item>
    /// </list>
    /// 主线程 Poll 驱动非阻塞 UDP Socket，所有事件在 Poll 内派发；延迟低于 TCP/WebSocket，适合实时对战。
    /// 可选握手令牌：客户端 <see cref="Token"/> 随 RequestConnection 发给服务端，<see cref="HandshakeTokenValidator"/>
    /// 返回非空字符串即拒绝（服务端回 Disconnect 带原因，客户端不再重试）。
    /// WebGL 不支持 UDP，请用 WebSocket 或 Fantasy 房间通道适配器。
    /// </summary>
    public sealed class KcpNetTransport : INetTransport, IClientConnectionCloser
    {
        private enum KcpHeader : byte
        {
            None = 0x00,
            RequestConnection = 0x01,
            WaitConfirmConnection = 0x02,
            ConfirmConnection = 0x03,
            RepeatChannelId = 0x04,
            ReceiveData = 0x06,
            Disconnect = 0x07,
        }

        private const int HeaderSize = 5;
        private const int Mtu = 470;
        private const int SendWindowSize = 8192;
        private const int ReceiveWindowSize = ushort.MaxValue;
        private const int MaxSendWindowSize = SendWindowSize * 2 > ReceiveWindowSize ? SendWindowSize * 2 : ReceiveWindowSize;
        private const int ConnectRetryIntervalMs = 500;
        private const int PendingTimeoutMs = 10_000;
        private const int MaxMessageBytes = 8 * 1024 * 1024;
        private const int ReceiveBufferSize = 2048;

        /// <summary>客户端握手携带的令牌（可选），服务端用 <see cref="HandshakeTokenValidator"/> 校验。</summary>
        public string Token { get; set; } = string.Empty;

        /// <summary>
        /// 服务端握手校验（可选）：参数是客户端 RequestConnection 带来的 token（无令牌时为空字符串）。
        /// 返回 null/空串放行；返回非空字符串拒绝，并回 Disconnect（payload 为原因文本）。
        /// </summary>
        public Func<string, string?>? HandshakeTokenValidator { get; set; }

        private sealed class ServerPeer
        {
            public int ConnId;
            public uint ChannelId;
            public IPEndPoint EndPoint = null!;
            public Kcp Kcp = null!;
            public bool Connected;
            public long CreatedMs;
        }

        private sealed class ClientPeer
        {
            public uint ChannelId;
            public Kcp Kcp = null!;
            public bool Connected;
        }

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private readonly long _epochMs = Clock.ElapsedMilliseconds;

        // ---------------- 服务端状态 ----------------
        private Socket? _serverSocket;
        private readonly byte[] _serverRecvBuffer = new byte[ReceiveBufferSize];
        private readonly Dictionary<uint, ServerPeer> _peersByChannel = new Dictionary<uint, ServerPeer>();
        private readonly Dictionary<int, ServerPeer> _peersByConn = new Dictionary<int, ServerPeer>();
        private readonly List<uint> _pendingRemovals = new List<uint>();
        private readonly List<int> _disconnectBuffer = new List<int>();
        private int _nextConnectionId = 1;

        // ---------------- 客户端状态 ----------------
        private Socket? _clientSocket;
        private IPEndPoint? _clientEndPoint;
        private ClientPeer? _clientPeer;
        private bool _clientConnecting;
        private long _clientLastRequestMs;
        private readonly byte[] _clientRecvBuffer = new byte[ReceiveBufferSize];
        private readonly byte[] _clientSendBuffer = new byte[HeaderSize];

        public event Action<int>? ClientConnected;
        public event Action<int>? ClientDisconnected;
        public event Action<int, byte[]>? DataReceived;

        public bool IsServerActive => _serverSocket != null;
        public bool IsClientActive => _clientSocket != null;
        public bool IsClientConnected => _clientPeer != null && _clientPeer.Connected && _clientSocket != null;

        private long NowMs => Clock.ElapsedMilliseconds - _epochMs;

        // ---------------- 启动 / 停止 ----------------

        public void StartServer(int port)
        {
            if (_serverSocket != null) StopServer();
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Any, port));
            socket.Blocking = false;
            _serverSocket = socket;
        }

        public void StartClient(string host, int port)
        {
            if (_clientSocket != null) StopClient(notify: false);

            IPEndPoint endpoint;
            try
            {
                endpoint = ResolveEndpoint(host, port);
            }
            catch (Exception e)
            {
                NetLog.Error($"KCP 解析地址失败 {host}:{port}: {e.Message}");
                return;
            }

            Socket socket;
            try
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Connect(endpoint); // UDP Connect 只记录对端，不发包
                socket.Blocking = false;
            }
            catch (Exception e)
            {
                NetLog.Error($"KCP 初始化 Socket 失败 {host}:{port}: {e.Message}");
                return;
            }

            _clientSocket = socket;
            _clientEndPoint = endpoint;
            _clientConnecting = true;
            _clientLastRequestMs = 0;
            _clientPeer = CreateClientPeer(NewChannelId());
            SendRequestConnection();
        }

        public void DisconnectClient(int connectionId)
        {
            if (!_peersByConn.TryGetValue(connectionId, out var peer)) return;
            if (_serverSocket != null)
            {
                try { SendServerHeader(peer.EndPoint, peer.ChannelId, KcpHeader.Disconnect, string.Empty); } catch { }
            }

            RemoveServerPeer(peer.ChannelId, notify: false);
            if (_disconnectBuffer.Count > 0) _disconnectBuffer.Remove(connectionId);
        }

        public void Stop()
        {
            StopServer();
            StopClient(notify: false);
        }

        private void StopServer()
        {
            var socket = _serverSocket;
            _serverSocket = null;

            if (socket != null)
            {
                foreach (var peer in _peersByChannel.Values)
                {
                    try { peer.Kcp.Dispose(); } catch { }
                }

                try { socket.Close(); } catch { }
            }

            _peersByChannel.Clear();
            _peersByConn.Clear();
            _pendingRemovals.Clear();
            _disconnectBuffer.Clear();
            _nextConnectionId = 1;
        }

        private void StopClient(bool notify)
        {
            var socket = _clientSocket;
            var peer = _clientPeer;
            var wasConnected = peer != null && peer.Connected;
            _clientSocket = null;
            _clientPeer = null;
            _clientEndPoint = null;
            _clientConnecting = false;

            if (socket != null)
            {
                // 已连接时通知对端断开（尽力而为）
                if (wasConnected)
                {
                    try
                    {
                        _clientSendBuffer[0] = (byte)KcpHeader.Disconnect;
                        if (peer != null) BinaryPrimitives.WriteUInt32LittleEndian(_clientSendBuffer.AsSpan(1, 4), peer.ChannelId);
                        socket.Send(_clientSendBuffer, 0, HeaderSize, SocketFlags.None);
                    }
                    catch
                    {
                        // 对端已不可达，忽略
                    }
                }

                try { socket.Close(); } catch { }
            }

            try { peer?.Kcp.Dispose(); } catch { }

            if (notify && wasConnected)
            {
                ClientDisconnected?.Invoke(0);
            }
        }

        private static IPEndPoint ResolveEndpoint(string host, int port)
        {
            if (IPAddress.TryParse(host, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
            {
                return new IPEndPoint(parsed, port);
            }

            var addresses = Dns.GetHostAddresses(host);
            for (var i = 0; i < addresses.Length; i++)
            {
                if (addresses[i].AddressFamily == AddressFamily.InterNetwork)
                {
                    return new IPEndPoint(addresses[i], port);
                }
            }

            throw new ArgumentException($"无法解析 IPv4 地址: {host}");
        }

        private static uint NewChannelId()
        {
            var bytes = new byte[4];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }

            var id = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            return id == 0 ? 1u : id;
        }

        private static Kcp CreateKcp(uint channelId, Action<byte[], int> output)
        {
            // output 的 buffer 是 KCP 内部输出缓冲，前 5 字节（Reserved）保留给 KcpHeader + ChannelId，payload 从 buffer[5] 开始
            var kcp = new Kcp(channelId, (buffer, count) => output(buffer, count), HeaderSize, Mtu);
            kcp.SetNoDelay(1, 5, 2, 1);
            kcp.SetWindowSize(SendWindowSize, ReceiveWindowSize);
            kcp.SetMinrto(30);
            return kcp;
        }

        private ClientPeer CreateClientPeer(uint channelId)
        {
            var peer = new ClientPeer { ChannelId = channelId };
            peer.Kcp = CreateKcp(channelId, (buffer, count) => SendClientKcpOutput(peer, buffer, count));
            return peer;
        }

        // ---------------- 发送 ----------------

        public void SendToClient(int connectionId, byte[] payload)
        {
            if (_serverSocket == null || payload == null) return;
            if (!_peersByConn.TryGetValue(connectionId, out var peer) || !peer.Connected) return;

            if (!SendOnKcp(peer.Kcp, payload, $"conn={connectionId}"))
            {
                RemoveServerPeer(peer.ChannelId, notify: true);
            }
        }

        public void SendToServer(byte[] payload)
        {
            if (_clientSocket == null || _clientPeer == null || !_clientPeer.Connected || payload == null) return;

            if (!SendOnKcp(_clientPeer.Kcp, payload, "client"))
            {
                StopClient(notify: true);
            }
        }

        private bool SendOnKcp(Kcp kcp, byte[] payload, string who)
        {
            if (payload.Length > MaxMessageBytes)
            {
                NetLog.Error($"KCP 消息超过上限 {MaxMessageBytes} 字节（{payload.Length}，{who}）");
                return true;
            }

            if (kcp.WaitSendCount > MaxSendWindowSize)
            {
                NetLog.Warning($"KCP 发送队列超过上限 {kcp.WaitSendCount} > {MaxSendWindowSize}（{who}），断开连接");
                return false;
            }

            var now = (uint)NowMs;
            kcp.Update(now);
            var sent = kcp.Send(payload);
            if (sent < 0)
            {
                NetLog.Error($"KCP Send 失败 {sent}（{who}）");
                return false;
            }

            // 立刻 flush 降低延迟；后续 Poll 里的 Update 负责重传与周期 flush
            kcp.Flush();
            return true;
        }

        private void SendClientKcpOutput(ClientPeer peer, byte[] buffer, int count)
        {
            var socket = _clientSocket;
            if (socket == null || count <= 0) return;

            buffer[0] = (byte)KcpHeader.ReceiveData;
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1, 4), peer.ChannelId);
            SendDatagram(socket, null, buffer, 0, count + HeaderSize);
        }

        private void SendRequestConnection()
        {
            if (_clientSocket == null || _clientPeer == null) return;

            var channelId = _clientPeer.ChannelId;
            var token = Token ?? string.Empty;
            byte[] datagram;

            if (token.Length == 0)
            {
                _clientSendBuffer[0] = (byte)KcpHeader.RequestConnection;
                BinaryPrimitives.WriteUInt32LittleEndian(_clientSendBuffer.AsSpan(1, 4), channelId);
                datagram = _clientSendBuffer;
            }
            else
            {
                var tokenBytes = Encoding.UTF8.GetBytes(token);
                datagram = new byte[HeaderSize + tokenBytes.Length];
                datagram[0] = (byte)KcpHeader.RequestConnection;
                BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(1, 4), channelId);
                Buffer.BlockCopy(tokenBytes, 0, datagram, HeaderSize, tokenBytes.Length);
            }

            SendDatagram(_clientSocket, null, datagram, 0, datagram.Length);
            _clientLastRequestMs = NowMs;
        }

        private void SendClientHeader(KcpHeader header)
        {
            if (_clientSocket == null || _clientPeer == null) return;

            _clientSendBuffer[0] = (byte)header;
            BinaryPrimitives.WriteUInt32LittleEndian(_clientSendBuffer.AsSpan(1, 4), _clientPeer.ChannelId);
            SendDatagram(_clientSocket, null, _clientSendBuffer, 0, HeaderSize);
        }

        private void SendServerHeader(IPEndPoint endpoint, uint channelId, KcpHeader header, string? reason = null)
        {
            var socket = _serverSocket;
            if (socket == null) return;

            byte[] datagram;
            if (string.IsNullOrEmpty(reason))
            {
                datagram = new byte[HeaderSize];
                datagram[0] = (byte)header;
                BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(1, 4), channelId);
            }
            else
            {
                var reasonBytes = Encoding.UTF8.GetBytes(reason!);
                datagram = new byte[HeaderSize + reasonBytes.Length];
                datagram[0] = (byte)header;
                BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(1, 4), channelId);
                Buffer.BlockCopy(reasonBytes, 0, datagram, HeaderSize, reasonBytes.Length);
            }

            SendDatagram(socket, endpoint, datagram, 0, datagram.Length);
        }

        private static void SendDatagram(Socket socket, IPEndPoint? endpoint, byte[] buffer, int offset, int count)
        {
            try
            {
                if (endpoint == null)
                {
                    socket.Send(buffer, offset, count, SocketFlags.None);
                }
                else
                {
                    socket.SendTo(buffer, offset, count, SocketFlags.None, endpoint);
                }
            }
            catch (SocketException e) when (
                e.SocketErrorCode == SocketError.WouldBlock ||
                e.SocketErrorCode == SocketError.IOPending ||
                e.SocketErrorCode == SocketError.NoBufferSpaceAvailable ||
                e.SocketErrorCode == SocketError.Interrupted ||
                e.SocketErrorCode == SocketError.ConnectionRefused ||
                e.SocketErrorCode == SocketError.ConnectionReset)
            {
                // 瞬时错误 / 对端不可达：交给接收侧或 KCP 重传处理
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception e)
            {
                NetLog.Warning($"KCP 发送异常: {e.Message}");
            }
        }

        // ---------------- Poll ----------------

        public void Poll()
        {
            PollServer();
            PollClient();
        }

        private void PollServer()
        {
            var socket = _serverSocket;
            if (socket == null) return;

            var now = NowMs;

            // 1) 更新所有已连接 peer 的 KCP（驱动重传 / flush）
            foreach (var peer in _peersByChannel.Values)
            {
                if (!peer.Connected) continue;
                try
                {
                    peer.Kcp.Update((uint)now);
                }
                catch (Exception e)
                {
                    NetLog.Warning($"KCP Update 异常 conn={peer.ConnId}: {e.Message}");
                    _pendingRemovals.Add(peer.ChannelId);
                }
            }

            // 2) 收包
            while (true)
            {
                int received;
                EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                try
                {
                    if (socket.Available <= 0) break;
                    received = socket.ReceiveFrom(_serverRecvBuffer, 0, _serverRecvBuffer.Length, SocketFlags.None, ref remote);
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock)
                {
                    break;
                }
                catch (SocketException e)
                {
                    NetLog.Warning($"KCP 服务端接收异常: {e.Message}");
                    break;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception e)
                {
                    NetLog.Warning($"KCP 服务端接收异常: {e.Message}");
                    break;
                }

                if (received < HeaderSize || remote is not IPEndPoint remoteEndPoint) continue;
                if (received - HeaderSize > Mtu) continue; // 超过 MTU 的包非法，丢弃

                HandleServerDatagram(remoteEndPoint, _serverRecvBuffer, received, now);
            }

            // 3) 清理：dead_link / 半连接超时
            foreach (var peer in _peersByChannel.Values)
            {
                if (!peer.Connected)
                {
                    if (now - peer.CreatedMs > PendingTimeoutMs)
                    {
                        _pendingRemovals.Add(peer.ChannelId);
                    }
                    continue;
                }

                if (peer.Kcp.State == uint.MaxValue)
                {
                    _pendingRemovals.Add(peer.ChannelId);
                }
            }

            for (var i = 0; i < _pendingRemovals.Count; i++)
            {
                RemoveServerPeer(_pendingRemovals[i], notify: true);
            }

            _pendingRemovals.Clear();
        }

        private void HandleServerDatagram(IPEndPoint remote, byte[] buffer, int received, long now)
        {
            var header = (KcpHeader)buffer[0];
            var channelId = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(1, 4));
            var payloadLength = received - HeaderSize;

            if (header == KcpHeader.RequestConnection)
            {
                HandleRequestConnection(remote, channelId, buffer, payloadLength, now);
                return;
            }

            if (!_peersByChannel.TryGetValue(channelId, out var peer))
            {
                return;
            }

            switch (header)
            {
                case KcpHeader.ConfirmConnection:
                {
                    if (peer.Connected)
                    {
                        // 客户端没收到 Confirm（重发 Request）时补发
                        SendServerHeader(peer.EndPoint, channelId, KcpHeader.ConfirmConnection);
                        return;
                    }

                    peer.Connected = true;
                    SendServerHeader(peer.EndPoint, channelId, KcpHeader.ConfirmConnection);
                    // 初始化 KCP 时间基准，之后由 Poll 的 Update 驱动
                    peer.Kcp.Update((uint)now);
                    ClientConnected?.Invoke(peer.ConnId);
                    break;
                }

                case KcpHeader.ReceiveData:
                {
                    if (!peer.Connected || payloadLength <= 0) return;

                    if (peer.Kcp.Input(new ReadOnlySpan<byte>(buffer, HeaderSize, payloadLength)) < 0)
                    {
                        RemoveServerPeer(channelId, notify: true);
                        return;
                    }

                    DrainServerMessages(peer);
                    break;
                }

                case KcpHeader.Disconnect:
                {
                    RemoveServerPeer(channelId, notify: peer.Connected);
                    break;
                }
            }
        }

        private void HandleRequestConnection(IPEndPoint remote, uint channelId, byte[] buffer, int payloadLength, long now)
        {
            if (_peersByChannel.TryGetValue(channelId, out var existing))
            {
                if (!existing.EndPoint.Equals(remote))
                {
                    // ChannelId 已被另一个客户端占用，让新客户端换一个
                    SendServerHeader(remote, channelId, KcpHeader.RepeatChannelId);
                    return;
                }

                // 同一客户端重发：已连接补发 Confirm，否则补发 WaitConfirm
                SendServerHeader(remote, channelId, existing.Connected ? KcpHeader.ConfirmConnection : KcpHeader.WaitConfirmConnection);
                return;
            }

            var validator = HandshakeTokenValidator;
            if (validator != null)
            {
                var token = payloadLength > 0 ? Encoding.UTF8.GetString(buffer, HeaderSize, payloadLength) : string.Empty;
                string? rejectReason;
                try
                {
                    rejectReason = validator(token);
                }
                catch (Exception e)
                {
                    rejectReason = "validator error: " + e.Message;
                }

                if (!string.IsNullOrEmpty(rejectReason))
                {
                    NetLog.Warning($"KCP 握手被拒绝 {remote}: {rejectReason}");
                    SendServerHeader(remote, channelId, KcpHeader.Disconnect, rejectReason);
                    return;
                }
            }

            var peer = new ServerPeer
            {
                ConnId = _nextConnectionId++,
                ChannelId = channelId,
                EndPoint = remote,
                CreatedMs = now,
            };
            peer.Kcp = CreateKcp(channelId, (buf, count) => SendServerKcpOutput(peer, buf, count));
            _peersByChannel[channelId] = peer;
            _peersByConn[peer.ConnId] = peer;

            SendServerHeader(remote, channelId, KcpHeader.WaitConfirmConnection);
        }

        private void SendServerKcpOutput(ServerPeer peer, byte[] buffer, int count)
        {
            var socket = _serverSocket;
            if (socket == null || count <= 0) return;

            buffer[0] = (byte)KcpHeader.ReceiveData;
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1, 4), peer.ChannelId);
            SendDatagram(socket, peer.EndPoint, buffer, 0, count + HeaderSize);
        }

        private void DrainServerMessages(ServerPeer peer)
        {
            while (_peersByChannel.ContainsKey(peer.ChannelId))
            {
                var size = peer.Kcp.PeekSize();
                if (size < 0) return;
                if (size > MaxMessageBytes)
                {
                    RemoveServerPeer(peer.ChannelId, notify: true);
                    return;
                }

                var message = new byte[size];
                var read = peer.Kcp.Receive(message);
                if (read < 0)
                {
                    RemoveServerPeer(peer.ChannelId, notify: true);
                    return;
                }

                if (size == 0) continue;
                DataReceived?.Invoke(peer.ConnId, message);
            }
        }

        private void RemoveServerPeer(uint channelId, bool notify)
        {
            if (!_peersByChannel.TryGetValue(channelId, out var peer)) return;
            _peersByChannel.Remove(channelId);
            _peersByConn.Remove(peer.ConnId);

            try { peer.Kcp.Dispose(); } catch { }

            if (notify && peer.Connected)
            {
                ClientDisconnected?.Invoke(peer.ConnId);
            }
        }

        private void PollClient()
        {
            var socket = _clientSocket;
            var peer = _clientPeer;
            if (socket == null || peer == null) return;

            var now = NowMs;

            // 连接中：定时重发 RequestConnection（UDP 握手包可能丢失）
            if (_clientConnecting && now - _clientLastRequestMs >= ConnectRetryIntervalMs)
            {
                SendRequestConnection();
            }

            // 收包
            while (true)
            {
                int received;
                try
                {
                    if (socket.Available <= 0) break;
                    received = socket.Receive(_clientRecvBuffer, 0, _clientRecvBuffer.Length, SocketFlags.None);
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock)
                {
                    break;
                }
                catch (SocketException e)
                {
                    // 服务器未监听时 Windows 上 connected UDP 会收到 ConnectionReset
                    NetLog.Warning($"KCP 客户端接收异常: {e.SocketErrorCode} {e.Message}");
                    StopClient(notify: peer.Connected);
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception e)
                {
                    NetLog.Warning($"KCP 客户端接收异常: {e.Message}");
                    StopClient(notify: peer.Connected);
                    return;
                }

                if (received < HeaderSize) continue;
                if (received - HeaderSize > Mtu) continue;

                var header = (KcpHeader)_clientRecvBuffer[0];
                var channelId = BinaryPrimitives.ReadUInt32LittleEndian(_clientRecvBuffer.AsSpan(1, 4));
                if (channelId != peer.ChannelId) continue;

                var payloadLength = received - HeaderSize;

                switch (header)
                {
                    case KcpHeader.WaitConfirmConnection:
                    {
                        if (_clientConnecting)
                        {
                            SendClientHeader(KcpHeader.ConfirmConnection);
                        }

                        break;
                    }

                    case KcpHeader.ConfirmConnection:
                    {
                        if (!_clientConnecting) break;

                        _clientConnecting = false;
                        peer.Connected = true;
                        peer.Kcp.Update((uint)now);
                        ClientConnected?.Invoke(0);
                        break;
                    }

                    case KcpHeader.RepeatChannelId:
                    {
                        if (!_clientConnecting) break;

                        // ChannelId 冲突：换一个新 id 重新握手
                        try { peer.Kcp.Dispose(); } catch { }
                        peer = CreateClientPeer(NewChannelId());
                        _clientPeer = peer;
                        SendRequestConnection();
                        break;
                    }

                    case KcpHeader.ReceiveData:
                    {
                        if (!peer.Connected || payloadLength <= 0) break;

                        if (peer.Kcp.Input(new ReadOnlySpan<byte>(_clientRecvBuffer, HeaderSize, payloadLength)) < 0)
                        {
                            StopClient(notify: true);
                            return;
                        }

                        DrainClientMessages(peer);
                        if (_clientPeer != peer) return;
                        break;
                    }

                    case KcpHeader.Disconnect:
                    {
                        if (_clientConnecting)
                        {
                            var reason = payloadLength > 0 ? Encoding.UTF8.GetString(_clientRecvBuffer, HeaderSize, payloadLength) : "服务器断开";
                            NetLog.Error($"KCP 握手被拒绝: {reason}");
                            StopClient(notify: false);
                            return;
                        }

                        if (peer.Connected)
                        {
                            StopClient(notify: true);
                            return;
                        }

                        break;
                    }
                }
            }

            // KCP 更新（重传 / flush）
            if (peer.Connected && _clientPeer == peer)
            {
                try
                {
                    peer.Kcp.Update((uint)now);
                }
                catch (Exception e)
                {
                    NetLog.Warning($"KCP 客户端 Update 异常: {e.Message}");
                    StopClient(notify: true);
                    return;
                }

                if (peer.Kcp.State == uint.MaxValue)
                {
                    NetLog.Warning("KCP 客户端重传超限（dead_link），断开连接");
                    StopClient(notify: true);
                }
            }
        }

        private void DrainClientMessages(ClientPeer peer)
        {
            while (_clientPeer == peer)
            {
                var size = peer.Kcp.PeekSize();
                if (size < 0) return;
                if (size > MaxMessageBytes)
                {
                    StopClient(notify: true);
                    return;
                }

                var message = new byte[size];
                var read = peer.Kcp.Receive(message);
                if (read < 0)
                {
                    StopClient(notify: true);
                    return;
                }

                if (size == 0) continue;
                DataReceived?.Invoke(0, message);
            }
        }
    }
#else
    /// <summary>WebGL 不支持 UDP Socket；联机请使用 WebSocket 或 Fantasy 房间通道适配器。</summary>
    public sealed class KcpNetTransport : INetTransport
    {
        public string Token { get; set; } = string.Empty;

        public Func<string, string?>? HandshakeTokenValidator { get; set; }

        public event Action<int>? ClientConnected;
        public event Action<int>? ClientDisconnected;
        public event Action<int, byte[]>? DataReceived;

        public bool IsServerActive => false;
        public bool IsClientActive => false;
        public bool IsClientConnected => false;

        public void StartServer(int port) => throw new NotSupportedException("WebGL 不支持 KcpNetTransport（UDP），请使用 WebSocket 或 Fantasy 通道");

        public void StartClient(string host, int port) => throw new NotSupportedException("WebGL 不支持 KcpNetTransport（UDP），请使用 WebSocket 或 Fantasy 通道");

        public void Stop() { }

        public void SendToClient(int connectionId, byte[] payload) { }

        public void SendToServer(byte[] payload) { }

        public void Poll() { }
    }
#endif
}
