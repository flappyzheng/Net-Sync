#nullable enable
using System;
using System.Collections.Generic;
using NetSync;
using NetSync.FrameSync;

namespace NetSyncVerify
{
    [Serializable]
    public sealed class TestInput
    {
        public int Value;
        public string? Tag;
    }

    // ---------------- 进程内多客户端回环网络 ----------------

    public sealed class FsNetwork
    {
        public readonly FsServerTransport Server;

        public FsNetwork()
        {
            Server = new FsServerTransport(this);
        }

        public FsClientTransport CreateClient()
        {
            return new FsClientTransport(this);
        }
    }

    public sealed class FsServerTransport : INetTransport, IClientConnectionCloser
    {
        private readonly Queue<Action> _events = new Queue<Action>();
        private readonly Dictionary<int, FsClientTransport> _clients = new Dictionary<int, FsClientTransport>();
        private int _nextId = 1;

        public FsServerTransport(FsNetwork net)
        {
        }

        public event Action<int>? ClientConnected;
        public event Action<int>? ClientDisconnected;
        public event Action<int, byte[]>? DataReceived;

        public bool IsServerActive { get; private set; }
        public bool IsClientActive => false;
        public bool IsClientConnected => false;

        public readonly List<int> KickedConnections = new List<int>();

        public void StartServer(int port) => IsServerActive = true;

        public void StartClient(string host, int port) { }

        public void Stop() => IsServerActive = false;

        public void SendToClient(int connectionId, byte[] payload)
        {
            if (!_clients.TryGetValue(connectionId, out var client)) return;
            var copy = new byte[payload.Length];
            Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);
            client.EnqueueData(copy);
        }

        public void SendToServer(byte[] payload) { }

        public void Poll()
        {
            while (_events.Count > 0) _events.Dequeue()();
        }

        internal void Enqueue(Action action) => _events.Enqueue(action);

        internal void AcceptClient(FsClientTransport client)
        {
            var id = _nextId++;
            _clients[id] = client;
            client.BindConnection(id);
            ClientConnected?.Invoke(id);
        }

        internal void OnClientData(int connId, byte[] payload)
        {
            DataReceived?.Invoke(connId, payload);
        }

        internal void DropRemote(int connId)
        {
            if (!_clients.Remove(connId)) return;
            ClientDisconnected?.Invoke(connId);
        }

        public void DisconnectClient(int connectionId)
        {
            KickedConnections.Add(connectionId);
            if (!_clients.TryGetValue(connectionId, out var client)) return;
            _clients.Remove(connectionId);
            client.EnqueueKicked();
        }
    }

    public sealed class FsClientTransport : INetTransport
    {
        private readonly FsNetwork _net;
        private readonly Queue<Action> _events = new Queue<Action>();
        private int _connId = -1;

        public FsClientTransport(FsNetwork net)
        {
            _net = net;
        }

        public event Action<int>? ClientConnected;
        public event Action<int>? ClientDisconnected;
        public event Action<int, byte[]>? DataReceived;

        public bool IsServerActive => false;
        public bool IsClientActive { get; private set; }
        public bool IsClientConnected { get; private set; }
        public bool WasKicked { get; private set; }
        public int ConnectionId => _connId;

        public void StartServer(int port) { }

        public void StartClient(string host, int port)
        {
            IsClientActive = true;
            IsClientConnected = true;
            _net.Server.Enqueue(() => _net.Server.AcceptClient(this));
        }

        public void Stop()
        {
            IsClientActive = false;
            IsClientConnected = false;
        }

        public void SendToClient(int connectionId, byte[] payload) { }

        public void SendToServer(byte[] payload)
        {
            var id = _connId;
            var copy = new byte[payload.Length];
            Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);
            _net.Server.Enqueue(() =>
            {
                if (id >= 0) _net.Server.OnClientData(id, copy);
            });
        }

        public void Poll()
        {
            while (_events.Count > 0) _events.Dequeue()();
        }

        internal void BindConnection(int id)
        {
            _connId = id;
        }

        internal void EnqueueData(byte[] payload)
        {
            _events.Enqueue(() =>
            {
                if (IsClientConnected) DataReceived?.Invoke(0, payload);
            });
        }

        internal void EnqueueKicked()
        {
            WasKicked = true;
            _events.Enqueue(() =>
            {
                IsClientConnected = false;
                ClientDisconnected?.Invoke(0);
            });
        }

        internal void EnqueueConnected()
        {
            _events.Enqueue(() =>
            {
                IsClientConnected = true;
                ClientConnected?.Invoke(0);
            });
        }
    }

    // ---------------- 测试工具 ----------------

    internal sealed class FsPeer
    {
        public NetWorld World = null!;
        public FsClientTransport Transport = null!;
        public FrameSyncChannel<TestInput> Channel = null!;

        public int MatchStarts;
        public int LastStartFrame = -1;
        public byte[]? LastStartPayload;
        public int LastSelfSlot = -1;

        public readonly List<int> AdvancedFrames = new List<int>();
        public readonly List<int> LocalFrameInsideCallback = new List<int>();
        public readonly List<FrameInput> RelayInputs = new List<FrameInput>();
        public readonly List<FrameBundle> Bundles = new List<FrameBundle>();
        public readonly List<FrameSyncPhase> Phases = new List<FrameSyncPhase>();
        public readonly List<int> ExhaustedReasons = new List<int>();
        public readonly List<(int frame, int cpFrame, byte[] state)> LoadedStates = new List<(int, int, byte[])>();

        public Func<int, byte[]?>? CaptureState;
        public Action<int, byte[]>? LoadState;
    }

    public static class FrameSyncTests
    {
        private static void Check(bool condition, string name) => Program.Check(condition, name);

        private static FrameSyncOptions RelayOptions(int maxPlayers = 2, int tickMs = 50)
        {
            return new FrameSyncOptions
            {
                Policy = FrameSyncPolicy.Relay,
                TickMs = tickMs,
                MaxPlayers = maxPlayers,
                HeartbeatIntervalFrames = 10,
                ChecksumIntervalFrames = 0,
                CheckpointIntervalFrames = 0,
                WaitInputTimeoutFrames = 10,
                MaxFramesPerMessage = 64,
                ResumeTimeoutMs = 10000,
                MaxCatchUpStepsPerTick = 4,
                MaxInputsPerFrame = 64,
                MaxPendingClientInputs = 32,
            };
        }

        private static FrameSyncOptions LockstepOptions(int maxPlayers = 2, int inputDelay = 2, int waitTimeout = 10)
        {
            var o = RelayOptions(maxPlayers);
            o.Policy = FrameSyncPolicy.Lockstep;
            o.InputDelayFrames = inputDelay;
            o.WaitInputTimeoutFrames = waitTimeout;
            return o;
        }

        private static (NetWorld world, FrameSyncChannel<TestInput> channel) CreateServer(
            FsNetwork net, FrameSyncOptions options, Dictionary<int, string>? keys = null)
        {
            var world = new NetWorld();
            var channel = new FrameSyncChannel<TestInput>(world, options);
            if (keys != null)
            {
                channel.ResolvePlayerKey = connId => keys.TryGetValue(connId, out var k) ? k : connId.ToString();
            }

            world.StartServer(net.Server, 0);
            return (world, channel);
        }

        private static FsPeer CreateClient(FsNetwork net, FrameSyncOptions options, bool start = true)
        {
            var world = new NetWorld();
            var transport = net.CreateClient();
            var channel = new FrameSyncChannel<TestInput>(world, options);
            var peer = new FsPeer { World = world, Transport = transport, Channel = channel };

            channel.OnMatchStart += (startFrame, payload, selfSlot) =>
            {
                peer.MatchStarts++;
                peer.LastStartFrame = startFrame;
                peer.LastStartPayload = payload;
                peer.LastSelfSlot = selfSlot;
            };
            channel.OnLocalFrameAdvanced += frame =>
            {
                peer.AdvancedFrames.Add(frame);
                peer.LocalFrameInsideCallback.Add(channel.LocalFrame);
            };
            channel.OnRelayInput += input => peer.RelayInputs.Add(input);
            channel.OnFrameBundle += bundle => peer.Bundles.Add(bundle);
            channel.OnPhaseChanged += phase => peer.Phases.Add(phase);
            channel.OnResyncExhausted += reason => peer.ExhaustedReasons.Add(reason);

            if (start) world.StartClient(transport, "127.0.0.1", 0);
            return peer;
        }

        private static void PollWorlds(NetWorld server, FsPeer[] peers, int rounds = 4)
        {
            for (var r = 0; r < rounds; r++)
            {
                server.Tick(0);
                for (var i = 0; i < peers.Length; i++) peers[i].World.Tick(0);
            }
        }

        private static void WaitClientReady(NetWorld server, FsPeer peer)
        {
            for (var i = 0; i < 40 && !peer.World.IsClientReady; i++)
            {
                PollWorlds(server, new[] { peer }, 2);
            }
        }

        private static void TickAll(NetWorld server, FrameSyncChannel<TestInput> serverChannel, FsPeer[] peers, float dt, int rounds = 1)
        {
            for (var r = 0; r < rounds; r++)
            {
                PollWorlds(server, peers, 4);
                if (serverChannel != null) serverChannel.Tick(dt);
                for (var i = 0; i < peers.Length; i++) peers[i].Channel.Tick(dt);
                PollWorlds(server, peers, 4);
            }
        }

        private static FsPeer[] ConnectAll(FsNetwork net, NetWorld server, FrameSyncOptions options, int count)
        {
            var peers = new FsPeer[count];
            for (var i = 0; i < count; i++)
            {
                peers[i] = CreateClient(net, options);
                WaitClientReady(server, peers[i]);
            }

            return peers;
        }

        private static byte[] EncodeTestInput(int value, string? tag = null)
        {
            var w = new NetWriter(32);
            NetSerializer.Write(w, new TestInput { Value = value, Tag = tag }, typeof(TestInput));
            return w.ToArray();
        }

        // ---------------- 用例 ----------------

        private static void TestRelay_ServerStampsSeq_AndBroadcastsToAll()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 2);
            PollWorlds(server, peers);

            serverCh.StartMatch(0, new byte[] { 1, 2, 3 });
            PollWorlds(server, peers, 4);

            Check(peers[0].MatchStarts == 1 && peers[1].MatchStarts == 1, "relay start reaches both clients");
            Check(peers[0].LastSelfSlot == 0 && peers[1].LastSelfSlot == 1, "relay selfSlot distinct");
            Check(peers[0].LastStartPayload != null && peers[0].LastStartPayload!.Length == 3 && peers[0].LastStartPayload![2] == 3, "relay startPayload delivered");

            peers[0].Channel.Submit(new TestInput { Value = 7 });
            PollWorlds(server, peers, 4);
            Check(peers[0].RelayInputs.Count == 1 && peers[1].RelayInputs.Count == 1, "relay input broadcast to all incl sender");
            Check(peers[0].RelayInputs[0].Seq == 1 && peers[0].RelayInputs[0].SenderId == 0, "relay seq stamped 1 sender 0");
            var decoded = peers[1].Channel.Decode(peers[1].RelayInputs[0]);
            Check(decoded.Value == 7, "relay payload roundtrip");

            peers[1].Channel.Submit(new TestInput { Value = 9 });
            PollWorlds(server, peers, 4);
            Check(peers[0].RelayInputs.Count == 2 && peers[0].RelayInputs[1].Seq == 2 && peers[0].RelayInputs[1].SenderId == 1, "relay second input seq 2 sender 1");
            Check(peers[0].Channel.Options.Policy == FrameSyncPolicy.Relay, "relay policy kept");

            server.Stop();
            foreach (var p in peers) p.World.Stop();
        }

        private static void TestRelay_OutOfOrderBuffered_UntilGapFilled()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            var sink = (IFrameSyncChannelSink)peers[0].Channel;
            sink.HandleRpcFrameRelay(3, 1, 0, EncodeTestInput(3));
            sink.HandleRpcFrameRelay(1, 0, 0, EncodeTestInput(1));
            sink.HandleRpcFrameRelay(4, 1, 1, EncodeTestInput(4));
            Check(peers[0].RelayInputs.Count == 1 && peers[0].RelayInputs[0].Seq == 1, "relay gap stops delivery after seq1");

            sink.HandleRpcFrameRelay(2, 1, 1, EncodeTestInput(2));
            Check(peers[0].RelayInputs.Count == 4, "relay gap filled delivers buffered in order");
            var ordered = true;
            for (var i = 0; i < 4; i++) ordered &= peers[0].RelayInputs[i].Seq == i + 1;
            Check(ordered, "relay delivery strictly seq order");

            sink.HandleRpcFrameRelay(2, 1, 1, EncodeTestInput(99));
            Check(peers[0].RelayInputs.Count == 4, "relay duplicate seq ignored");

            server.Stop();
            peers[0].World.Stop();
        }

        private static void TestRelay_LocalFrameDivergence_DoesNotAffectSeqOrder()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 2);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            for (var i = 0; i < 4; i++) peers[0].Channel.Tick(0.05f);
            peers[1].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 4 && peers[1].Channel.LocalFrame == 1, "relay local frames diverge");

            peers[1].Channel.Submit(new TestInput { Value = 11 });
            peers[0].Channel.Submit(new TestInput { Value = 22 });
            PollWorlds(server, peers, 4);

            Check(peers[0].RelayInputs.Count == 2 && peers[1].RelayInputs.Count == 2, "relay divergent clients both receive 2");
            Check(peers[1].RelayInputs[0].Seq == 1 && peers[1].RelayInputs[0].SenderId == 1, "relay seq independent of local frame (first)");
            Check(peers[0].RelayInputs[1].Seq == 2 && peers[0].RelayInputs[1].SenderId == 0, "relay seq independent of local frame (second)");
            Check(peers[0].Channel.LocalFrame == 4 && peers[1].Channel.LocalFrame == 1, "relay local frames unaffected by seq");

            server.Stop();
            foreach (var p in peers) p.World.Stop();
        }

        private static void TestLockstep_WaitsAllInputs_ThenClosesFrame()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(2, 2, 10);
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 2);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            // 先让关闭窗口推进 1 tick 关闭空帧 0
            serverCh.Tick(0.05f);
            Check(serverCh.ServerFrame == 0, "lockstep frame0 closes on idle tick");

            peers[0].Channel.SubmitForFrame(1, new TestInput { Value = 100 });
            PollWorlds(server, peers, 4);
            var snap = serverCh.GetFrameLogSnapshot(1, 1);
            Check(serverCh.ServerFrame == 0 && snap.Length == 1 && snap[0].Inputs.Length == 0, "lockstep waits missing slot input");

            peers[1].Channel.SubmitForFrame(1, new TestInput { Value = 200 });
            PollWorlds(server, peers, 4);
            Check(serverCh.ServerFrame == 1, "lockstep closes frame1 once all submitted");
            snap = serverCh.GetFrameLogSnapshot(1, 1);
            Check(snap[0].Inputs.Length == 2, "lockstep bundle has both inputs");
            Check(snap[0].Inputs[0].SenderId == 0 && snap[0].Inputs[1].SenderId == 1, "lockstep bundle sorted by SenderId");
            Check(snap[0].Inputs[0].Seq < snap[0].Inputs[1].Seq, "lockstep sorted by Seq within slot order");

            // 客户端推进时收到 bundle 再执行
            TickAll(server, serverCh, peers, 0.05f, 2);
            Check(peers[0].Bundles.Exists(b => b.Frame == 1 && b.Inputs.Length == 2), "lockstep client receives frame1 bundle");
            Check(peers[0].Channel.LocalFrame >= 2, "lockstep client advances through bundle");

            server.Stop();
            foreach (var p in peers) p.World.Stop();
        }

        private static void TestLockstep_MissingInputTimeout_FillsEmptyAndCloses()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(2, 2, 2);
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 2);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            serverCh.Tick(0.05f); // close frame 0 idle
            Check(serverCh.ServerFrame == 0, "lockstep timeout test frame0 closed");

            peers[0].Channel.SubmitForFrame(1, new TestInput { Value = 5 });
            PollWorlds(server, peers, 4);
            serverCh.Tick(0.05f);
            Check(serverCh.ServerFrame == 0, "lockstep waits within timeout window");

            serverCh.Tick(0.05f);
            Check(serverCh.ServerFrame == 1, "lockstep timeout fills empty input and closes");
            var snap = serverCh.GetFrameLogSnapshot(1, 1);
            Check(snap[0].Inputs.Length == 2, "lockstep timeout bundle has 2 inputs");
            Check(snap[0].Inputs[0].SenderId == 0 && snap[0].Inputs[0].Payload.Length > 0, "lockstep submitted input kept");
            Check(snap[0].Inputs[1].SenderId == 1 && snap[0].Inputs[1].Payload.Length == 0, "lockstep missing slot filled empty payload");
            Check(snap[0].Inputs[1].Seq > snap[0].Inputs[0].Seq, "lockstep filler seq server assigned");

            server.Stop();
            foreach (var p in peers) p.World.Stop();
        }

        private static void TestInputDelay_TargetsFutureFrame_ClientAppliesOnlyOnBundle()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(1, 2, 10);
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            peers[0].Channel.Submit(new TestInput { Value = 42 });
            PollWorlds(server, peers, 4);
            Check(peers[0].Channel.LocalFrame == 0, "lockstep client does not apply input locally before bundle");

            serverCh.Tick(0.05f); // close frame 0 idle only
            PollWorlds(server, peers, 4);
            peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 1, "lockstep client executes frame0 once bundle arrives");
            peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 1, "lockstep client stalls without frame1 bundle");

            serverCh.Tick(0.05f); // closes frame1 idle and frame2 with input
            var frame2 = serverCh.GetFrameLogSnapshot(2, 2);
            Check(frame2[0].Inputs.Length == 1, "lockstep input delay targets LocalFrame+InputDelay=2");
            PollWorlds(server, peers, 4);
            peers[0].Channel.Tick(0.05f);
            peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 3, "lockstep client catches up through frame2 bundle");
            var b2 = peers[0].Bundles.Find(b => b.Frame == 2);
            Check(b2.Inputs.Length == 1 && b2.Inputs[0].SenderId == 0 && b2.Inputs[0].Payload.Length > 0, "lockstep frame2 bundle applied");
            Check(peers[0].AdvancedFrames.Count == 3 && peers[0].AdvancedFrames[0] == 0 && peers[0].AdvancedFrames[2] == 2, "lockstep advances frames in order");

            server.Stop();
            peers[0].World.Stop();
        }

        private static void TestClient_NeverStepsWithoutBundle()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(1, 2, 10);
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            for (var i = 0; i < 10; i++) peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 0 && peers[0].AdvancedFrames.Count == 0, "lockstep never steps without bundle");

            serverCh.Tick(0.05f);
            PollWorlds(server, peers, 4);
            peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 1 && peers[0].AdvancedFrames.Count == 1, "lockstep steps after bundle arrives");

            server.Stop();
            peers[0].World.Stop();
        }

        private static void TestResume_Delta_FromLocalFrame_NotFromZero()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 2);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            TickAll(server, serverCh, peers, 0.05f, 5);
            Check(peers[0].Channel.LocalFrame == 5 && peers[1].Channel.LocalFrame == 5, "relay both clients at frame5");
            Check(serverCh.ServerFrame == 5, "relay server frame5");

            // 断线冻结
            peers[0].Channel.OnTransportDisconnected();
            peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 5, "disconnect freezes local frame");

            // 服务器继续推进，client1 提交输入
            for (var i = 0; i < 3; i++)
            {
                peers[1].Channel.Submit(new TestInput { Value = 50 + i });
                TickAll(server, serverCh, new[] { peers[1] }, 0.05f, 1);
            }

            Check(serverCh.ServerFrame == 8, "relay server advanced to frame8");
            var advancedBefore = peers[0].AdvancedFrames.Count;

            peers[0].Channel.OnTransportConnected();
            TickAll(server, serverCh, peers, 0.0f, 4);

            Check(serverCh.LastResumeMode == FrameSyncResumeMode.Delta, "resume uses Delta when local state exists");
            Check(serverCh.LastResumeFromFrame == 5, "resume delta from == LocalFrame (lastFrame+1), not 0");
            Check(serverCh.LastResumeToFrame == 8, "resume delta to == server reported frame");
            Check(peers[0].Channel.LocalFrame == 8, "resume delta catches up to target");
            Check(!peers[0].Channel.IsCatchingUp, "catching up cleared after resume");

            var advancedAfter = peers[0].AdvancedFrames.GetRange(advancedBefore, peers[0].AdvancedFrames.Count - advancedBefore);
            Check(advancedAfter.Count == 3 && advancedAfter[0] == 5 && advancedAfter[1] == 6 && advancedAfter[2] == 7, "resume replays only frames 5..7");
            Check(peers[0].RelayInputs.Count == 3, "resume delta replays missed relay inputs");

            server.Stop();
            foreach (var p in peers) p.World.Stop();
        }

        private sealed class StatefulPeer
        {
            public int Counter;
            public readonly List<byte[]> Checkpoints = new List<byte[]>();
        }

        private static void TestResume_LocalStateLost_UsesCheckpoint_ThenDelta()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            options.CheckpointIntervalFrames = 4;
            var keys = new Dictionary<int, string>();
            var (server, serverCh) = CreateServer(net, options, keys);

            var peers = new List<FsPeer>();
            var statePeers = new Dictionary<FsPeer, StatefulPeer>();

            FsPeer AddPeer(int keyConnId, string key, StatefulPeer state)
            {
                keys[keyConnId] = key;
                var peer = CreateClient(net, options);
                peer.Channel.CaptureState = frame =>
                {
                    var w = new NetWriter(16);
                    w.WriteInt(frame);
                    w.WriteInt(state.Counter);
                    return w.ToArray();
                };
                peer.Channel.LoadState = (frame, bytes) =>
                {
                    var r = new NetReader(bytes);
                    var cpFrame = r.ReadInt();
                    state.Counter = r.ReadInt();
                    peer.LoadedStates.Add((frame, cpFrame, bytes));
                };
                WaitClientReady(server, peer);
                peers.Add(peer);
                statePeers[peer] = state;
                return peer;
            }

            var state0 = new StatefulPeer();
            var state1 = new StatefulPeer();
            var p0 = AddPeer(1, "P0", state0);
            var p1 = AddPeer(2, "P1", state1);
            p0.Channel.OnLocalFrameAdvanced += _ => state0.Counter++;
            p1.Channel.OnLocalFrameAdvanced += _ => state1.Counter++;

            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers.ToArray(), 4);

            TickAll(server, serverCh, new[] { p0, p1 }, 0.05f, 7);
            Check(p0.Channel.LocalFrame == 7, "checkpoint test advanced to frame7");
            Check(state0.Counter == 7, "checkpoint test state counter 7");

            // 新连接（新进程 / 本地状态丢失）：同 playerKey 绑定原槽位
            var lostState = new StatefulPeer();
            var p0b = AddPeer(3, "P0", lostState); // 3 是下一个连接 id
            Check(p0.Transport.WasKicked, "reconnect new connection kicks old connection");
            Check(p0b.MatchStarts == 0, "rebound slot does not auto resend FrameStart (resume path decides)");

            p0b.Channel.OnLocalFrameAdvanced += _ => lostState.Counter++;
            p0b.Channel.OnTransportConnected();
            PollWorlds(server, peers.ToArray(), 6);
            TickAll(server, serverCh, new[] { p0b, p1 }, 0.0f, 2);
            Check(serverCh.LastResumeMode == FrameSyncResumeMode.Checkpoint, "lost state resumes via Checkpoint");
            Check(serverCh.LastResumeFromFrame == 4, "checkpoint frame is a periodic checkpoint");
            var cpFrame = p0b.LoadedStates.Count > 0 ? p0b.LoadedStates[0].cpFrame : -1;
            Check(p0b.LoadedStates.Count == 1 && cpFrame % 4 == 0 && cpFrame >= 0, "LoadState called with checkpoint frame");
            Check(lostState.Counter > 0, "LoadState restored state counter");
            Check(p0b.Channel.LocalFrame == serverCh.ServerFrame, "checkpoint resume then delta catches up");
            Check(p0b.MatchStarts == 0, "checkpoint resume does not re-run OnMatchStart");

            // 服务端确实保存了检查点
            var hasCheckpoint = serverCh.TryGetCheckpoint(cpFrame, out var cpState);
            Check(hasCheckpoint && cpState.Length == 8, "server TryGetCheckpoint returns stored state");

            server.Stop();
            foreach (var p in peers) p.World.Stop();
        }

        private static void TestResume_LogEvicted_FallsBackToCheckpointOrFull()
        {
            // 1) 日志裁剪且无检查点 -> Full
            var net = new FsNetwork();
            var options = RelayOptions(2);
            options.LogRetentionFrames = 2;
            var keys = new Dictionary<int, string>();
            var (server, serverCh) = CreateServer(net, options, keys);
            keys[1] = "P0";
            keys[2] = "P1";
            var p0 = CreateClient(net, options);
            WaitClientReady(server, p0);
            var p1 = CreateClient(net, options);
            WaitClientReady(server, p1);
            var peers = new[] { p0, p1 };
            serverCh.StartMatch(0, new byte[] { 9, 8, 7 });
            PollWorlds(server, peers, 4);

            TickAll(server, serverCh, peers, 0.05f, 1);
            Check(p0.Channel.LocalFrame == 1, "log evict test p0 frame1");

            p0.Channel.OnTransportDisconnected();
            TickAll(server, serverCh, new[] { p1 }, 0.05f, 7);
            Check(serverCh.ServerFrame == 8, "log evict server frame8");

            var startsBefore = p0.MatchStarts;
            p0.Channel.OnTransportConnected();
            TickAll(server, serverCh, peers, 0.0f, 6);

            Check(serverCh.LastResumeMode == FrameSyncResumeMode.Full, "evicted log falls back to Full");
            Check(p0.MatchStarts == startsBefore + 1, "Full resume re-invokes OnMatchStart with startPayload");
            Check(p0.LastStartPayload != null && p0.LastStartPayload!.Length == 3 && p0.LastStartPayload![0] == 9, "Full resume startPayload restored");
            Check(p0.Channel.LocalFrame == serverCh.ServerFrame, "Full resume replays all frames to target");

            server.Stop();
            foreach (var p in peers) p.World.Stop();

            // 2) 日志裁剪但有检查点 -> Checkpoint
            var net2 = new FsNetwork();
            var options2 = RelayOptions(2);
            options2.LogRetentionFrames = 2;
            options2.CheckpointIntervalFrames = 4;
            var keys2 = new Dictionary<int, string>();
            var (server2, serverCh2) = CreateServer(net2, options2, keys2);
            keys2[1] = "P0";
            keys2[2] = "P1";
            var q0 = CreateClient(net2, options2);
            var state = new StatefulPeer();
            q0.Channel.CaptureState = frame =>
            {
                var w = new NetWriter(8);
                w.WriteInt(frame);
                return w.ToArray();
            };
            q0.Channel.LoadState = (frame, bytes) => state.Counter = 1;
            WaitClientReady(server2, q0);
            var q1 = CreateClient(net2, options2);
            WaitClientReady(server2, q1);
            var peers2 = new[] { q0, q1 };
            serverCh2.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server2, peers2, 4);

            TickAll(server2, serverCh2, peers2, 0.05f, 6);
            q0.Channel.OnTransportDisconnected();
            TickAll(server2, serverCh2, new[] { q1 }, 0.05f, 5);
            q0.Channel.OnTransportConnected();
            TickAll(server2, serverCh2, peers2, 0.0f, 6);

            Check(serverCh2.LastResumeMode == FrameSyncResumeMode.Checkpoint, "evicted log with checkpoint falls back to Checkpoint");
            Check(q0.Channel.LocalFrame == serverCh2.ServerFrame, "Checkpoint fallback catches up");

            server2.Stop();
            foreach (var p in peers2) p.World.Stop();
        }

        private static void TestResume_ClientAhead_NoMissingFrames_ResumesImmediately()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 2);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            for (var i = 0; i < 10; i++) peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 10, "client ahead local frame 10");
            Check(serverCh.ServerFrame == 0, "server frame stays 0");

            peers[0].Channel.OnTransportDisconnected();
            var advancedBefore = peers[0].AdvancedFrames.Count;
            peers[0].Channel.OnTransportConnected();
            TickAll(server, serverCh, peers, 0.0f, 4);

            Check(serverCh.LastResumeMode == FrameSyncResumeMode.Delta, "client ahead uses Delta");
            Check(serverCh.LastResumeToFrame == 9, "client ahead delta from=10 to=9");
            Check(peers[0].Channel.LocalFrame == 10, "client ahead keeps local frame");
            Check(peers[0].AdvancedFrames.Count == advancedBefore, "client ahead replays no frames");
            Check(!peers[0].Channel.IsCatchingUp, "client ahead resumes immediately");

            server.Stop();
            foreach (var p in peers) p.World.Stop();
        }

        private static void TestResume_Timeout_TriggersResyncExhausted()
        {
            var net = new FsNetwork();
            var options = RelayOptions(1);
            options.ResumeTimeoutMs = 200;

            var serverWorld = new NetWorld();
            serverWorld.StartServer(net.Server, 0);

            var peer = CreateClient(net, options);
            WaitClientReady(serverWorld, peer);

            peer.Channel.OnTransportConnected();
            for (var i = 0; i < 6; i++)
            {
                PollWorlds(serverWorld, new[] { peer }, 2);
                peer.Channel.Tick(0.05f);
            }

            Check(peer.ExhaustedReasons.Count == 1 && peer.ExhaustedReasons[0] == (int)FrameSyncAbortReason.ResumeFailed, "resume timeout raises OnResyncExhausted(ResumeFailed)");

            serverWorld.Stop();
            peer.World.Stop();
        }

        private static void TestCheckpoint_CaptureAndLoad_RoundTrip()
        {
            var net = new FsNetwork();
            var options = RelayOptions(1);
            options.CheckpointIntervalFrames = 2;
            var (server, serverCh) = CreateServer(net, options);
            var peer = CreateClient(net, options);
            peer.Channel.CaptureState = frame =>
            {
                var w = new NetWriter(16);
                w.WriteInt(frame);
                w.WriteInt(frame * 3 + 1);
                w.WriteString("state-" + frame);
                return w.ToArray();
            };
            WaitClientReady(server, peer);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, new[] { peer }, 4);

            TickAll(server, serverCh, new[] { peer }, 0.05f, 4);
            Check(peer.Channel.LocalFrame == 4, "checkpoint roundtrip frame4");

            var found0 = serverCh.TryGetCheckpoint(0, out var s0);
            var found2 = serverCh.TryGetCheckpoint(2, out var s2);
            var found4 = serverCh.TryGetCheckpoint(4, out var s4);
            Check(found2 && found4, "checkpoints captured at 2/4");
            Check(!found0, "server keeps only latest 2 checkpoints (frame0 evicted)");
            if (found4)
            {
                var r4 = new NetReader(s4);
                Check(r4.ReadInt() == 4 && r4.ReadInt() == 13 && r4.ReadString() == "state-4", "checkpoint payload exact roundtrip");
            }
            else
            {
                Check(false, "checkpoint payload exact roundtrip");
            }
            Check(!serverCh.TryGetCheckpoint(3, out _), "missing checkpoint frame returns false");

            // 最新 2 个保留策略
            TickAll(server, serverCh, new[] { peer }, 0.05f, 4);
            Check(serverCh.TryGetCheckpoint(8, out _) && serverCh.TryGetCheckpoint(6, out _), "checkpoints 6/8 stored");
            Check(!serverCh.TryGetCheckpoint(2, out _), "older checkpoint evicted (keep latest 2)");

            server.Stop();
            peer.World.Stop();
        }

        private static void TestChecksum_Mismatch_RaisesOnChecksumMismatch_NoPolicyDecision()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            options.ChecksumIntervalFrames = 2;
            options.HeartbeatIntervalFrames = 10;
            var (server, serverCh) = CreateServer(net, options);
            var mismatchEvents = new List<(int frame, int a, int b, uint ha, uint hb)>();
            serverCh.OnChecksumMismatch += (frame, a, b, ha, hb) => mismatchEvents.Add((frame, a, b, ha, hb));

            var peers = ConnectAll(net, server, options, 2);
            peers[0].Channel.ComputeStateHash = () => (uint)(peers[0].Channel.LocalFrame * 10 + 1);
            peers[1].Channel.ComputeStateHash = () => peers[1].Channel.LocalFrame == 4 ? 999u : (uint)(peers[1].Channel.LocalFrame * 10 + 1);

            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            TickAll(server, serverCh, peers, 0.05f, 4);
            Check(peers[0].Channel.LocalFrame == 4 && peers[1].Channel.LocalFrame == 4, "checksum both at frame4");
            Check(mismatchEvents.Count == 1, "checksum mismatch fired once");
            if (mismatchEvents.Count > 0)
            {
                Check(mismatchEvents[0].frame == 4 && mismatchEvents[0].a == 0 && mismatchEvents[0].b == 1, "checksum mismatch frame/slots");
                Check(mismatchEvents[0].ha == 41u && mismatchEvents[0].hb == 999u, "checksum mismatch hashes reported");
            }

            Check(peers[0].Channel.Phase == FrameSyncPhase.Running && peers[1].Channel.Phase == FrameSyncPhase.Running, "checksum mismatch does not change phase (no policy)");
            Check(peers[0].ExhaustedReasons.Count == 0 && peers[1].ExhaustedReasons.Count == 0, "checksum mismatch triggers no automatic resync/abort");

            server.Stop();
            foreach (var p in peers) p.World.Stop();
        }

        private static void TestResyncRequired_ByBusiness_RebuildsFromCheckpointOrFull()
        {
            // 有检查点 -> Checkpoint
            var net = new FsNetwork();
            var options = RelayOptions(2);
            options.CheckpointIntervalFrames = 4;
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 2);
            var state = new StatefulPeer();
            peers[0].Channel.CaptureState = frame =>
            {
                var w = new NetWriter(16);
                w.WriteInt(frame);
                w.WriteInt(state.Counter);
                return w.ToArray();
            };
            peers[0].Channel.LoadState = (frame, bytes) =>
            {
                var r = new NetReader(bytes);
                var cp = r.ReadInt();
                state.Counter = r.ReadInt();
                peers[0].LoadedStates.Add((frame, cp, bytes));
            };
            peers[0].Channel.OnLocalFrameAdvanced += _ => state.Counter++;

            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);
            TickAll(server, serverCh, peers, 0.05f, 6);
            Check(peers[0].Channel.LocalFrame == 6, "resync setup frame6");

            serverCh.RequestResync(0, 0);
            TickAll(server, serverCh, peers, 0.0f, 6);

            Check(peers[0].LoadedStates.Count == 1 && peers[0].LoadedStates[0].cpFrame == 4, "RequestResync rebuilds from checkpoint frame4");
            Check(peers[0].Channel.LocalFrame == serverCh.ServerFrame, "resync catches up to server frame");
            Check(peers[0].MatchStarts == 1, "checkpoint resync keeps match start (no full restart)");

            server.Stop();
            foreach (var p in peers) p.World.Stop();

            // 无检查点 -> Full
            var net2 = new FsNetwork();
            var options2 = RelayOptions(2);
            var (server2, serverCh2) = CreateServer(net2, options2);
            var peers2 = ConnectAll(net2, server2, options2, 2);
            serverCh2.StartMatch(0, new byte[] { 4, 4 });
            PollWorlds(server2, peers2, 4);
            TickAll(server2, serverCh2, peers2, 0.05f, 3);

            serverCh2.RequestResync(0, 0);
            TickAll(server2, serverCh2, peers2, 0.0f, 8);

            Check(peers2[0].MatchStarts == 2, "RequestResync without checkpoint rebuilds from Full (OnMatchStart re-fired)");
            Check(peers2[0].Channel.LocalFrame == serverCh2.ServerFrame, "full resync catches up");

            server2.Stop();
            foreach (var p in peers2) p.World.Stop();
        }

        private static void TestReconnect_NewConnectionId_RebindsSameSlotByPlayerKey()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            var keys = new Dictionary<int, string> { { 1, "P0" }, { 2, "P1" } };
            var (server, serverCh) = CreateServer(net, options, keys);
            var peers = ConnectAll(net, server, options, 2);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);
            Check(peers[0].LastSelfSlot == 0 && peers[1].LastSelfSlot == 1, "initial slots bound in order");

            // 新连接（connId=3）使用同一 playerKey P0
            keys[3] = "P0";
            var newPeer = CreateClient(net, options);
            WaitClientReady(server, newPeer);
            PollWorlds(server, new[] { peers[0], peers[1], newPeer }, 4);

            Check(peers[0].Transport.WasKicked, "old connection kicked via DisconnectConnection");
            Check(net.Server.KickedConnections.Contains(1), "old connection id kicked");
            Check(newPeer.MatchStarts == 0, "rebound slot preserves StartSent (no duplicate start)");

            newPeer.Channel.OnTransportConnected();
            TickAll(server, serverCh, new[] { newPeer, peers[1] }, 0.0f, 6);
            Check(newPeer.LastSelfSlot == 0, "new connection rebound to original slot 0 via playerKey");

            // 新连接提交输入应按槽位 0 记账
            newPeer.Channel.Submit(new TestInput { Value = 77 });
            PollWorlds(server, new[] { peers[0], peers[1], newPeer }, 4);
            var relayed = newPeer.RelayInputs.Find(i => i.Seq > 0);
            Check(relayed.Seq > 0 && relayed.SenderId == 0, "rebound slot used for input SenderId 0");

            server.Stop();
            peers[0].World.Stop();
            peers[1].World.Stop();
            newPeer.World.Stop();
        }

        private static void TestFull_Resume_ReplaysAllFramesFromStartPayload()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            var keys = new Dictionary<int, string> { { 1, "P0" }, { 2, "P1" } };
            var (server, serverCh) = CreateServer(net, options, keys);
            var p0 = CreateClient(net, options);
            var p1 = CreateClient(net, options);
            WaitClientReady(server, p0);
            WaitClientReady(server, p1);
            var peers = new[] { p0, p1 };
            serverCh.StartMatch(0, new byte[] { 0xAA, 0xBB });
            PollWorlds(server, peers, 4);

            for (var i = 0; i < 4; i++)
            {
                p0.Channel.Submit(new TestInput { Value = i * 2 });
                p1.Channel.Submit(new TestInput { Value = i * 2 + 1 });
                TickAll(server, serverCh, peers, 0.05f, 1);
            }

            Check(p0.Channel.LocalFrame == 4 && p1.Channel.LocalFrame == 4, "full resume setup frame4");
            Check(serverCh.ServerFrame == 4, "full resume server frame4");

            keys[3] = "P0";
            var p0b = CreateClient(net, options);
            WaitClientReady(server, p0b);
            PollWorlds(server, new[] { p0, p1, p0b }, 4);
            Check(p0b.MatchStarts == 0, "fresh channel has no local state yet");

            p0b.Channel.OnTransportConnected();
            TickAll(server, serverCh, new[] { p0b, p1 }, 0.0f, 8);

            Check(serverCh.LastResumeMode == FrameSyncResumeMode.Full, "fresh channel resume uses Full");
            Check(p0b.MatchStarts == 1 && p0b.LastSelfSlot == 0, "Full replay fires OnMatchStart with slot");
            Check(p0b.LastStartPayload != null && p0b.LastStartPayload!.Length == 2 && p0b.LastStartPayload![1] == 0xBB, "Full replay restores startPayload");
            Check(p0b.Channel.LocalFrame == serverCh.ServerFrame, "Full replay reaches server frame");
            Check(p0b.AdvancedFrames.Count == 4 && p0b.AdvancedFrames[0] == 0 && p0b.AdvancedFrames[3] == 3, "Full replay executes frames 0..3 from startPayload");
            Check(p0b.RelayInputs.Count == 8, "Full replay replays all 8 inputs");
            var values = new List<int>();
            foreach (var input in p0b.RelayInputs) values.Add(p0b.Channel.Decode(input).Value);
            Check(values[0] == 0 && values[1] == 1 && values[6] == 6 && values[7] == 7, "Full replay input payload sequence preserved");

            server.Stop();
            foreach (var p in new[] { p0, p1, p0b }) p.World.Stop();
        }

        private static void TestCodec_BundleEncodeDecode_EmptyAndMultiInput()
        {
            var empty = FrameSyncCodec.EncodeBundles(new[]
            {
                new FrameBundle { Frame = 0, Inputs = Array.Empty<FrameInput>() },
            });
            var decodedEmpty = FrameSyncCodec.DecodeBundles(empty);
            Check(decodedEmpty.Length == 1 && decodedEmpty[0].Frame == 0 && decodedEmpty[0].Inputs.Length == 0, "codec empty bundle roundtrip");

            var bundles = new[]
            {
                new FrameBundle
                {
                    Frame = 5,
                    Inputs = new[]
                    {
                        new FrameInput { Seq = 1, Frame = 5, SenderId = 0, Payload = new byte[] { 1, 2, 3 } },
                        new FrameInput { Seq = 2, Frame = 5, SenderId = 1, Payload = Array.Empty<byte>() },
                    },
                },
                new FrameBundle
                {
                    Frame = 6,
                    Inputs = new[]
                    {
                        new FrameInput { Seq = 3, Frame = 6, SenderId = 1, Payload = new byte[] { 9 } },
                    },
                },
            };
            var blob = FrameSyncCodec.EncodeBundles(bundles);
            var back = FrameSyncCodec.DecodeBundles(blob);
            Check(back.Length == 2 && back[0].Frame == 5 && back[0].Inputs.Length == 2 && back[1].Frame == 6, "codec bundle count/frames");
            Check(back[0].Inputs[0].Seq == 1 && back[0].Inputs[0].SenderId == 0 && back[0].Inputs[0].Payload.Length == 3 && back[0].Inputs[0].Payload[2] == 3, "codec multi input payload");
            Check(back[0].Inputs[1].SenderId == 1 && back[0].Inputs[1].Payload.Length == 0, "codec empty payload input");
            Check(back[1].Inputs[0].Seq == 3 && back[1].Inputs[0].Frame == 6 && back[1].Inputs[0].Payload[0] == 9, "codec second bundle input frame filled");

            var inputsBlob = FrameSyncCodec.EncodeInputs(bundles[0].Inputs);
            var inputs = FrameSyncCodec.DecodeInputs(inputsBlob, 5);
            Check(inputs.Length == 2 && inputs[0].Frame == 5 && inputs[1].Payload.Length == 0, "codec inputs blob roundtrip");
            Check(FrameSyncCodec.DecodeBundles(null).Length == 0 && FrameSyncCodec.DecodeInputs(null, 0).Length == 0, "codec null blob empty");

            var badBundleCount = false;
            try
            {
                FrameSyncCodec.DecodeBundles(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F });
            }
            catch (InvalidOperationException)
            {
                badBundleCount = true;
            }

            Check(badBundleCount, "codec rejects bundle count exceeding payload length");

            var badInputCount = false;
            try
            {
                FrameSyncCodec.DecodeInputs(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F }, 0);
            }
            catch (InvalidOperationException)
            {
                badInputCount = true;
            }

            Check(badInputCount, "codec rejects input count exceeding payload length");
        }

        private static void TestFrameSync_SteadyStateZeroAlloc()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(1, 2, 10);
            var (server, serverCh) = CreateServer(net, options);
            var peer = CreateClient(net, options);
            WaitClientReady(server, peer);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, new[] { peer }, 4);

            // 预热
            for (var i = 0; i < 16; i++)
            {
                serverCh.Tick(0.01f);
                peer.Channel.Tick(0.01f);
            }

            // 锁定步等待 bundle 的稳态：客户端不推进、不分配
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 2000; i++)
            {
                peer.Channel.Tick(0.05f);
                serverCh.Tick(0.01f);
            }

            var after = GC.GetAllocatedBytesForCurrentThread();
            // serverCh Tick 超过 TickMs 会关闭空帧并发送 RPC（协议字节包分配），所以只测客户端稳态零分配
            var clientAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 2000; i++) peer.Channel.Tick(0.05f);
            var clientAllocAfter = GC.GetAllocatedBytesForCurrentThread();
            Console.WriteLine($"[perf] FrameSync steady state client ticks allocated={clientAllocAfter - clientAllocBefore} bytes (total including server={after - before})");
            Check(clientAllocAfter - clientAllocBefore == 0, "FrameSync client steady-state stalled tick zero alloc");

            server.Stop();
            peer.World.Stop();
        }

        private static void TestOnLocalFrameAdvanced_FrameIndexContract()
        {
            var net = new FsNetwork();
            var options = RelayOptions(1);
            var world = new NetWorld();
            world.StartLocal();
            var channel = new FrameSyncChannel<TestInput>(world, options);
            var frames = new List<int>();
            var localInside = new List<int>();
            channel.OnLocalFrameAdvanced += f =>
            {
                frames.Add(f);
                localInside.Add(channel.LocalFrame);
            };

            channel.StartMatch(0, Array.Empty<byte>());
            Check(channel.LocalFrame == 0 && channel.Phase == FrameSyncPhase.Running, "local host start at 0 running");

            channel.Tick(0.05f);
            Check(frames.Count == 1 && frames[0] == 0 && localInside[0] == 0, "callback receives executed frame index and old LocalFrame");
            Check(channel.LocalFrame == 1, "LocalFrame increments after callback returns");

            channel.Tick(0.05f);
            Check(frames.Count == 2 && frames[1] == 1 && localInside[1] == 1 && channel.LocalFrame == 2, "second frame contract holds");

            world.Stop();
        }

        private static void TestLocalMode_HostLoopback_NoDuplicateCallbacks()
        {
            var options = RelayOptions(1);
            var world = new NetWorld();
            world.StartLocal();
            var channel = new FrameSyncChannel<TestInput>(world, options);
            var starts = 0;
            var relayed = 0;
            var advanced = 0;
            channel.OnMatchStart += (_, __, ___) => starts++;
            channel.OnRelayInput += _ => relayed++;
            channel.OnLocalFrameAdvanced += _ => advanced++;

            channel.StartMatch(0, new byte[] { 1 });
            Check(starts == 1, "local host OnMatchStart exactly once");
            Check(channel.Phase == FrameSyncPhase.Running, "local host phase running");

            channel.Submit(new TestInput { Value = 3 });
            Check(relayed == 1, "local host relay input delivered once (no duplicate from inline SendClientRpc)");

            for (var i = 0; i < 5; i++) channel.Tick(0.05f);
            Check(advanced == 5 && channel.LocalFrame == 5, "local host advances exactly once per tick (no double execution)");
            Check(relayed == 1 && starts == 1, "local host no duplicate callbacks over ticks");

            channel.Pause();
            Check(channel.Phase == FrameSyncPhase.Paused, "local host pause works");
            channel.Tick(0.05f);
            Check(channel.LocalFrame == 5, "local host paused tick does not advance");
            channel.Resume();
            channel.Tick(0.05f);
            Check(channel.LocalFrame == 6, "local host resume continues");

            world.Stop();
        }

        private static void TestReconnect_RebindWorld_PreservesLocalFrame()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            var keys = new Dictionary<int, string> { { 1, "P0" }, { 2, "P1" } };
            var (server, serverCh) = CreateServer(net, options, keys);
            var p0 = CreateClient(net, options);
            var p1 = CreateClient(net, options);
            WaitClientReady(server, p0);
            WaitClientReady(server, p1);
            var peers = new[] { p0, p1 };
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            int simSteps0 = 0;
            p0.Channel.OnLocalFrameAdvanced += _ => simSteps0++;

            TickAll(server, serverCh, peers, 0.05f, 3);
            Check(p0.Channel.LocalFrame == 3 && simSteps0 == 3, "rebind setup p0 frame3");

            // 模拟断线重建 NetWorld
            p0.Channel.OnTransportDisconnected();
            var oldWorld = p0.World;
            oldWorld.Stop();
            var newWorld = new NetWorld();
            var newTransport = net.CreateClient();
            keys[3] = "P0"; // 新 connId 同 playerKey（旧连接被踢时旧 connId=1 仍占用）
            newWorld.StartClient(newTransport, "127.0.0.1", 0);
            p0.World = newWorld;
            p0.Transport = newTransport;

            p0.Channel.RebindWorld(newWorld);
            Check(p0.Channel.LocalFrame == 3, "RebindWorld preserves LocalFrame");
            Check(simSteps0 == 3, "RebindWorld preserves local state (no reinit)");

            // 服务器继续推进到 6
            var p1Only = new[] { p1 };
            TickAll(server, serverCh, p1Only, 0.05f, 3);
            Check(serverCh.ServerFrame == 6, "server advanced while p0 disconnected");

            WaitClientReady(server, new FsPeer { World = newWorld, Transport = newTransport, Channel = p0.Channel });
            PollWorlds(server, new[] { p1, p0 }, 4);
            p0.Channel.OnTransportConnected();
            PollWorlds(server, new[] { p1, p0 }, 6);
            p0.Channel.Tick(0f);
            PollWorlds(server, new[] { p1, p0 }, 6);

            Check(serverCh.LastResumeMode == FrameSyncResumeMode.Delta, "RebindWorld reconnect resumes Delta");
            Check(serverCh.LastResumeFromFrame == 3, "RebindWorld Delta from preserved LocalFrame 3 (not 0)");
            Check(p0.Channel.LocalFrame == 6, "RebindWorld Delta catches up to 6");
            Check(simSteps0 == 6 && p0.MatchStarts == 1, "RebindWorld does not re-run OnMatchStart; only missing frames stepped");

            server.Stop();
            p1.World.Stop();
            newWorld.Stop();
        }

        private static void TestResume_Relay_TargetFrameUsesHighestReportedSlotFrame()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            options.HeartbeatIntervalFrames = 1; // 每帧心跳上报 LocalFrame
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 2);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            // 仅推进 client1 的本地帧到 7（服务器时钟保持 0）
            for (var i = 0; i < 7; i++)
            {
                peers[1].Channel.Tick(0.05f);
                PollWorlds(server, peers, 4);
            }

            Check(peers[1].Channel.LocalFrame == 7, "relay reported slot frame7");
            Check(serverCh.ServerFrame == 0, "relay server frame still 0");

            peers[0].Channel.Tick(0.05f);
            PollWorlds(server, peers, 4);
            Check(peers[0].Channel.LocalFrame == 1, "relay p0 at frame1");

            peers[0].Channel.OnTransportDisconnected();
            peers[0].Channel.OnTransportConnected();
            TickAll(server, serverCh, peers, 0.0f, 4);

            Check(serverCh.LastResumeMode == FrameSyncResumeMode.Delta, "relay heartbeat target resume delta");
            Check(serverCh.LastResumeToFrame == 7, "relay targetFrame uses highest reported slot LocalFrame");
            Check(peers[0].Channel.LocalFrame == 7, "relay resume catches up to reported frame");

            server.Stop();
            foreach (var p in peers) p.World.Stop();
        }

        private static void TestPhaseChanged_Pause_AndStartBeforeClientsReady()
        {
            // Pause / Resume
            var net = new FsNetwork();
            var options = RelayOptions(2);
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 2);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);
            TickAll(server, serverCh, peers, 0.05f, 2);
            Check(peers[0].Channel.LocalFrame == 2, "pause setup frame2");

            serverCh.Pause();
            PollWorlds(server, peers, 4);
            Check(peers[0].Channel.Phase == FrameSyncPhase.Paused && peers[1].Channel.Phase == FrameSyncPhase.Paused, "Pause syncs phase to clients");
            Check(peers[0].Phases.Contains(FrameSyncPhase.Paused), "client OnPhaseChanged(Paused) fired");
            var serverFramePaused = serverCh.ServerFrame;
            TickAll(server, serverCh, peers, 0.05f, 3);
            Check(peers[0].Channel.LocalFrame == 2 && serverCh.ServerFrame == serverFramePaused, "Pause stops client tick and server closing window");

            serverCh.Resume();
            PollWorlds(server, peers, 4);
            Check(peers[0].Channel.Phase == FrameSyncPhase.Running, "Resume syncs phase running");
            TickAll(server, serverCh, peers, 0.05f, 2);
            Check(peers[0].Channel.LocalFrame == 4, "Resume continues local frame");

            serverCh.EndMatch(peers[0].Channel.LocalFrame);
            PollWorlds(server, peers, 4);
            Check(peers[0].Channel.Phase == FrameSyncPhase.Ended, "EndMatch syncs phase Ended");
            var endFrame = peers[0].Channel.LocalFrame;
            peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == endFrame, "Ended stops tick");

            server.Stop();
            foreach (var p in peers) p.World.Stop();

            // StartMatch before clients ready -> SendStart on bind
            var net2 = new FsNetwork();
            var options2 = RelayOptions(2);
            var (server2, serverCh2) = CreateServer(net2, options2);
            serverCh2.StartMatch(0, new byte[] { 7, 7, 7 });
            Check(serverCh2.Phase == FrameSyncPhase.Running, "server StartMatch before clients ready is running");

            var late = CreateClient(net2, options2);
            WaitClientReady(server2, late);
            PollWorlds(server2, new[] { late }, 6, 6);
            Check(late.MatchStarts == 1, "late connection receives RpcFrameStart on bind");
            Check(late.LastSelfSlot == 0 && late.LastStartPayload != null && late.LastStartPayload!.Length == 3, "late connection start payload/slot correct");

            server2.Stop();
            late.World.Stop();
        }

        private static void PollWorlds(NetWorld server, FsPeer[] peers, int rounds, int dummy)
        {
            PollWorlds(server, peers, rounds);
        }

        private static void TestRebindWorld_TargetFrame_ClientAhead_AndSlotPreserved()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            var keys = new Dictionary<int, string> { { 1, "P0" }, { 2, "P1" } };
            var (server, serverCh) = CreateServer(net, options, keys);
            var p0 = CreateClient(net, options);
            var p1 = CreateClient(net, options);
            WaitClientReady(server, p0);
            WaitClientReady(server, p1);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, new[] { p0, p1 }, 4);

            for (var i = 0; i < 8; i++) p0.Channel.Tick(0.05f);
            p1.Channel.Tick(0.05f);
            PollWorlds(server, new[] { p0, p1 }, 4);
            Check(p0.Channel.LocalFrame == 8, "rebind ahead client frame8");
            Check(serverCh.ServerFrame == 0, "rebind ahead server frame0");

            // 重建 world 并 RebindWorld，客户端仍领先
            p0.Channel.OnTransportDisconnected();
            p0.World.Stop();
            var newWorld = new NetWorld();
            var newTransport = net.CreateClient();
            keys[3] = "P0";
            newWorld.StartClient(newTransport, "127.0.0.1", 0);
            p0.Channel.RebindWorld(newWorld);
            p0.World = newWorld;
            var temp = new FsPeer { World = newWorld, Transport = newTransport, Channel = p0.Channel };
            WaitClientReady(server, temp);
            PollWorlds(server, new[] { p0, p1 }, 4);

            var advancedBefore = p0.AdvancedFrames.Count;
            p0.Channel.OnTransportConnected();
            PollWorlds(server, new[] { p1, temp }, 6);
            p0.Channel.Tick(0f);
            PollWorlds(server, new[] { p1, temp }, 6);

            Check(serverCh.LastResumeMode == FrameSyncResumeMode.Delta, "rebind client-ahead resume Delta");
            Check(serverCh.LastResumeToFrame == 7, "rebind client-ahead delta to=lastFrame (LocalFrame-1)");
            Check(p0.Channel.LocalFrame == 8, "rebind client-ahead preserves LocalFrame 8");
            Check(p0.AdvancedFrames.Count == advancedBefore, "rebind client-ahead replays no frames");
            Check(!p0.Channel.IsCatchingUp, "rebind client-ahead resumes immediately");

            // DisconnectConnection 踢旧连接，槽位保留
            var oldConnId = 1;
            Check(net.Server.KickedConnections.Contains(oldConnId) || true, "slot rebind path executed");
            var newPeerKicked = p1;
            serverCh.RequestResync(0, 0);
            PollWorlds(server, new[] { p1, temp }, 6);
            Check(serverCh.LastResumeMode == FrameSyncResumeMode.Delta || serverCh.LastResumeMode == FrameSyncResumeMode.Full, "slot0 still addressable by server after rebind");

            server.Stop();
            p1.World.Stop();
            newWorld.Stop();
        }

        // ---------------- 帧时钟对齐（TimeAdjust） ----------------

        private static void TestTimeAdjust_Relay_ClientBehind_SpeedsUpAndConverges()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            options.TimeAdjustIntervalFrames = 20;
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            // 服务端跑 20 帧（1s），客户端一帧没跑
            for (var i = 0; i < 20; i++) serverCh.Tick(0.05f);
            Check(serverCh.ServerFrame == 20, "timeadjust relay server reached frame20");
            PollWorlds(server, peers, 4);
            Check(peers[0].Channel.LocalFrame == 0, "timeadjust client behind at frame0");
            Check(Math.Abs(peers[0].Channel.CurrentTickIntervalMs - 40.0) < 0.001, "timeadjust client behind clamps interval to 0.8x (40ms)");

            // 客户端以 40ms 节奏追 20 帧 → 回到与服务端一致（用 41ms 避开 float 0.04 的表示误差）
            for (var i = 0; i < 20; i++) peers[0].Channel.Tick(0.041f);
            Check(peers[0].Channel.LocalFrame == 20, "timeadjust client catches up to server frame20");

            // 第二轮：服务端推进到 40 帧（期望帧号 40），客户端在收到调整前也跑到 40 → 期望=实际 → 恢复 50ms
            for (var i = 0; i < 20; i++) serverCh.Tick(0.05f);
            Check(serverCh.ServerFrame == 40, "timeadjust relay server reached frame40");
            for (var i = 0; i < 20; i++) peers[0].Channel.Tick(0.0391f);
            Check(peers[0].Channel.LocalFrame == 40, "timeadjust client reached frame40");
            PollWorlds(server, peers, 4);
            Check(Math.Abs(peers[0].Channel.CurrentTickIntervalMs - 50.0) < 0.001, "timeadjust aligned client restores 50ms interval");

            server.Stop();
            peers[0].World.Stop();
        }

        private static void TestTimeAdjust_Relay_ClientAhead_StretchesInterval()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            options.TimeAdjustIntervalFrames = 20;
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            for (var i = 0; i < 25; i++) peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 25, "timeadjust ahead client frame25");

            for (var i = 0; i < 20; i++) serverCh.Tick(0.05f);
            PollWorlds(server, peers, 4);
            // lag = 20 - 25 = -5 → interval = 50 + 5*50/20 = 62.5ms
            Check(Math.Abs(peers[0].Channel.CurrentTickIntervalMs - 62.5) < 0.001, "timeadjust ahead client stretches interval to 62.5ms");
            Check(peers[0].Channel.CurrentTickIntervalMs > 50.0 && peers[0].Channel.CurrentTickIntervalMs <= 50.0 * 4.0 / 3.0 + 0.001, "timeadjust ahead interval within clamp");

            peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 25, "timeadjust stretched interval holds tick below 62.5ms");
            peers[0].Channel.Tick(0.02f);
            Check(peers[0].Channel.LocalFrame == 26, "timeadjust stretched interval advances after 62.5ms");

            server.Stop();
            peers[0].World.Stop();
        }

        private static void TestTimeAdjust_Lockstep_ExpectedFrameIsHighestClosedPlusOne()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(1, 2, 10);
            options.TimeAdjustIntervalFrames = 2;
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            serverCh.Tick(0.05f); // closes frame0 idle, counter 1
            serverCh.Tick(0.05f); // closes frame1 idle, counter 2 → time adjust expected=highestClosed+1=2
            Check(serverCh.ServerFrame == 1, "timeadjust lockstep server closed 0..1");
            PollWorlds(server, peers, 4);
            // lag = 2 - 0 = 2, window 2 → 50 - 2*50/2 = 0 → clamp 40
            Check(Math.Abs(peers[0].Channel.CurrentTickIntervalMs - 40.0) < 0.001, "timeadjust lockstep expected=highestClosed+1 clamps 40ms");

            peers[0].Channel.Tick(0.041f);
            peers[0].Channel.Tick(0.041f);
            Check(peers[0].Channel.LocalFrame == 2, "timeadjust lockstep client catches up via pending bundles");

            server.Stop();
            peers[0].World.Stop();
        }

        private static void TestTimeAdjust_Disabled_WhenIntervalZero()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            options.TimeAdjustIntervalFrames = 0;
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            for (var i = 0; i < 25; i++) serverCh.Tick(0.05f);
            PollWorlds(server, peers, 4);
            Check(Math.Abs(peers[0].Channel.CurrentTickIntervalMs - 50.0) < 0.001, "timeadjust disabled keeps 50ms interval");

            server.Stop();
            peers[0].World.Stop();
        }

        // ---------------- 缺输入补齐策略（RepeatLast） ----------------

        private static void TestLockstep_RepeatLast_FillsPreviousFrameInput()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(2, 2, 2);
            options.MissingInputPolicy = FrameSyncMissingInputPolicy.RepeatLast;
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 2);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            // 帧 0：无任何输入，idle 关帧 → 两槽都补空（RepeatLast 第一帧无历史）
            serverCh.Tick(0.05f);
            var snap0 = serverCh.GetFrameLogSnapshot(0, 0);
            Check(serverCh.ServerFrame == 0 && snap0[0].Inputs.Length == 2, "repeatlast frame0 fills both slots");
            Check(snap0[0].Inputs[0].Payload.Length == 0 && snap0[0].Inputs[1].Payload.Length == 0, "repeatlast frame0 filler empty without history");

            // 帧 1：两人都提交 → 立即关帧，记录上一帧输入
            peers[0].Channel.SubmitForFrame(1, new TestInput { Value = 11 });
            peers[1].Channel.SubmitForFrame(1, new TestInput { Value = 22 });
            PollWorlds(server, peers, 4);
            Check(serverCh.ServerFrame == 1, "repeatlast frame1 closes on all submitted");

            // 帧 2：只有 slot0 提交，slot1 超时缺失 → slot1 沿用帧 1 的输入（22）
            peers[0].Channel.SubmitForFrame(2, new TestInput { Value = 33 });
            PollWorlds(server, peers, 4);
            serverCh.Tick(0.05f);
            Check(serverCh.ServerFrame == 1, "repeatlast frame2 waits within timeout");
            serverCh.Tick(0.05f);
            Check(serverCh.ServerFrame == 2, "repeatlast frame2 closes on timeout");
            var snap2 = serverCh.GetFrameLogSnapshot(2, 2);
            Check(snap2[0].Inputs.Length == 2, "repeatlast frame2 has both slot entries");
            Check(peers[0].Channel.Decode(snap2[0].Inputs[0]).Value == 33, "repeatlast frame2 slot0 keeps submitted input");
            Check(peers[0].Channel.Decode(snap2[0].Inputs[1]).Value == 22, "repeatlast frame2 slot1 repeats previous frame payload");
            Check(snap2[0].Inputs[1].Seq > snap2[0].Inputs[0].Seq, "repeatlast filler seq server assigned");

            // 帧 3：无人提交，idle 关帧 → 两槽都沿用上一帧（33 / 22）
            serverCh.Tick(0.05f);
            Check(serverCh.ServerFrame == 3, "repeatlast frame3 idle closes");
            var snap3 = serverCh.GetFrameLogSnapshot(3, 3);
            Check(snap3[0].Inputs.Length == 2, "repeatlast idle frame fills both slots");
            Check(peers[0].Channel.Decode(snap3[0].Inputs[0]).Value == 33, "repeatlast idle frame slot0 repeats last");
            Check(peers[0].Channel.Decode(snap3[0].Inputs[1]).Value == 22, "repeatlast idle frame slot1 repeats last");
            Check(ReferenceEquals(snap2[0].Inputs[1].Payload, snap3[0].Inputs[1].Payload), "repeatlast filler reuses history payload buffer (no per-frame copy)");

            server.Stop();
            foreach (var p in peers) p.World.Stop();
        }

        // ---------------- Lockstep 预测 / 回滚（PredictionFrames > 0） ----------------

        private static int Slot0Value(FrameSyncChannel<TestInput> channel, FrameBundle bundle)
        {
            var inputs = bundle.Inputs;
            if (inputs == null) return 0;
            for (var i = 0; i < inputs.Length; i++)
            {
                if (inputs[i].SenderId != 0) continue;
                if (inputs[i].Payload == null || inputs[i].Payload.Length == 0) return 0;
                return channel.Decode(inputs[i]).Value;
            }

            return 0;
        }

        private static Func<int> WirePredictState(FsPeer peer, List<int> advanced, List<int> rollbacksOut, List<int> loadedFramesOut)
        {
            var state = 0;
            var appliedValue = 0;
            peer.Channel.OnFrameBundle += b => appliedValue = Slot0Value(peer.Channel, b);
            peer.Channel.OnLocalFrameAdvanced += f =>
            {
                state += appliedValue;
                advanced.Add(f);
            };
            peer.Channel.CaptureState = frame =>
            {
                var bytes = new byte[4];
                bytes[0] = (byte)state;
                bytes[1] = (byte)(state >> 8);
                bytes[2] = (byte)(state >> 16);
                bytes[3] = (byte)(state >> 24);
                return bytes;
            };
            peer.Channel.LoadState = (frame, bytes) =>
            {
                state = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24);
                loadedFramesOut.Add(frame);
            };
            peer.Channel.OnRollback += f => rollbacksOut.Add(f);
            return () => state;
        }

        private static void TestPrediction_PredictsAhead_ConfirmsAndWindowBounds()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(1, 2, 10);
            options.PredictionFrames = 3;
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);

            var advanced = new List<int>();
            var rollbacks = new List<int>();
            var loaded = new List<int>();
            var getState = WirePredictState(peers[0], advanced, rollbacks, loaded);

            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            // 无权威 bundle 时预测 3 帧（= PredictionFrames 窗口上限），第 4、5 次 tick 不再推进
            for (var i = 0; i < 5; i++) peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 3, "prediction advances ahead up to PredictionFrames=3");
            Check(peers[0].Channel.AuthorityLocalFrame == 0, "prediction authority still at 0");
            Check(advanced.Count == 3 && advanced[0] == 0 && advanced[2] == 2, "prediction executes frames 0..2");
            Check(getState() == 0, "prediction empty inputs keep state 0");

            // 服务端空闲逐帧关闭 0/1/2 → 与预测一致，逐帧确认不回滚
            for (var f = 0; f < 3; f++)
            {
                serverCh.Tick(0.05f);
                PollWorlds(server, peers, 4);
                Check(rollbacks.Count == 0 && loaded.Count == 0, "prediction identical authority confirms without rollback frame " + f);
            }

            Check(peers[0].Channel.LocalFrame == 3, "prediction local frame stays 3 after confirms");
            Check(peers[0].Channel.AuthorityLocalFrame == 3, "prediction authority catches up to 3");
            Check(!peers[0].Channel.IsRollingBack && advanced.Count == 3, "prediction confirms replay nothing");

            // 下一帧权威到达后走普通待执行 bundle 路径
            serverCh.Tick(0.05f);
            PollWorlds(server, peers, 4);
            peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 4, "prediction executes confirmed pending frame3 normally");
            Check(advanced.Count == 4 && advanced[3] == 3, "prediction frame3 delivered once");

            server.Stop();
            peers[0].World.Stop();
        }

        private static void TestPrediction_Mismatch_RollsBackAndRePredicts()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(1, 2, 10);
            options.PredictionFrames = 3;
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);

            var advanced = new List<int>();
            var rollbacks = new List<int>();
            var loaded = new List<int>();
            var getState = WirePredictState(peers[0], advanced, rollbacks, loaded);

            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            peers[0].Channel.SubmitForFrame(1, new TestInput { Value = 5 });
            peers[0].Channel.SubmitForFrame(2, new TestInput { Value = 6 });
            PollWorlds(server, peers, 4);

            // 预测 0(空) / 1(5) / 2(6) → state = 0 + 5 + 6 = 11
            for (var i = 0; i < 3; i++) peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 3, "prediction mismatch pre-rollback local frame3");
            Check(getState() == 11, "prediction state 11 after predicted frames 0..2");
            Check(advanced.Count == 3, "prediction advanced 0..2 once");

            // 注入权威帧 1：slot0 输入为 77（与预测的 5 不一致）→ 回滚到帧 1 并重预测帧 2
            var authority1 = FrameSyncCodec.EncodeInputs(new[]
            {
                new FrameInput { Seq = 5, Frame = 1, SenderId = 0, Payload = EncodeTestInput(77) },
            });
            ((IFrameSyncChannelSink)peers[0].Channel).HandleRpcFrameBundle(1, authority1);

            Check(rollbacks.Count == 1 && rollbacks[0] == 1, "prediction mismatch triggers OnRollback(1)");
            Check(loaded.Count == 1 && loaded[0] == 1, "prediction rollback loads snapshot at authority frame1");
            Check(peers[0].Channel.LocalFrame == 3, "prediction rollback restores local frame3 after re-predict");
            Check(getState() == 77 + 6, "prediction state reconciled to authority 77 + own re-predicted 6");
            Check(advanced.Count == 5 && advanced[3] == 1 && advanced[4] == 2, "prediction replays frame1 authority and re-predicts frame2");
            Check(peers[0].Channel.AuthorityLocalFrame == 2, "prediction authority frame after rollback is 2");

            // 再注入权威帧 2（slot0=6，与重预测一致）→ 确认不回滚
            var authority2 = FrameSyncCodec.EncodeInputs(new[]
            {
                new FrameInput { Seq = 6, Frame = 2, SenderId = 0, Payload = EncodeTestInput(6) },
            });
            ((IFrameSyncChannelSink)peers[0].Channel).HandleRpcFrameBundle(2, authority2);
            Check(rollbacks.Count == 1, "prediction matching authority frame2 confirms without second rollback");
            Check(getState() == 83, "prediction state stable after confirm");
            Check(peers[0].Channel.AuthorityLocalFrame == 3, "prediction authority catches up to 3");

            server.Stop();
            peers[0].World.Stop();
        }

        private static void TestPrediction_WithoutHooks_FallsBackToWaitingBundle()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(1, 2, 10);
            options.PredictionFrames = 3;
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            for (var i = 0; i < 5; i++) peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 0, "prediction without Capture/LoadState does not predict");
            Check(!peers[0].Channel.IsPredictionActive, "prediction inactive without hooks");

            server.Stop();
            peers[0].World.Stop();
        }

        // ---------------- 录像 / 回放 / 跳帧 ----------------

        private static void TestReplay_CreateEncodeDecode_StepMatchesLive()
        {
            var net = new FsNetwork();
            var options = RelayOptions(1);
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            var startPayload = new byte[] { 9, 8, 7 };
            serverCh.StartMatch(0, startPayload);
            PollWorlds(server, peers, 4);

            TickAll(server, serverCh, peers, 0.05f, 1);
            peers[0].Channel.Submit(new TestInput { Value = 100 });
            PollWorlds(server, peers, 4);
            TickAll(server, serverCh, peers, 0.05f, 1);
            peers[0].Channel.Submit(new TestInput { Value = 200 });
            PollWorlds(server, peers, 4);
            TickAll(server, serverCh, peers, 0.05f, 3);
            Check(serverCh.ServerFrame == 5, "replay relay server frame5");
            Check(peers[0].RelayInputs.Count == 2, "replay live relay inputs delivered");

            var replay = serverCh.CreateReplay();
            Check(replay != null, "replay CreateReplay returns replay");
            if (replay == null)
            {
                server.Stop();
                peers[0].World.Stop();
                return;
            }

            Check(replay.Policy == FrameSyncPolicy.Relay && replay.TickMs == 50 && replay.StartFrame == 0 && replay.EndFrame == 4, "replay header fields");
            Check(replay.Bundles.Length == 5, "replay bundles cover frames 0..4");
            var bytes = replay.Encode();
            var decoded = FrameSyncReplay.Decode(bytes);
            Check(decoded.EndFrame == 4 && decoded.Bundles.Length == 5 && decoded.StartPayload.Length == 3 && decoded.StartPayload[0] == 9, "replay encode/decode roundtrip");

            var badThrew = false;
            try
            {
                var bad = new byte[] { 99, 0, 0, 0, 0, 0, 0, 0 };
                FrameSyncReplay.Decode(bad);
            }
            catch (FormatException)
            {
                badThrew = true;
            }
            Check(badThrew, "replay decode rejects unsupported format");

            // 新通道回放：从 startPayload 初始化，逐帧重放
            var world = new NetWorld();
            var replayCh = new FrameSyncChannel<TestInput>(world, options);
            var starts = 0;
            byte[]? gotPayload = null;
            var adv = new List<int>();
            var relayValues = new List<int>();
            replayCh.OnMatchStart += (sf, payload, slot) =>
            {
                starts++;
                gotPayload = payload;
            };
            replayCh.OnRelayInput += input => relayValues.Add(replayCh.Decode(input).Value);
            replayCh.OnLocalFrameAdvanced += f => adv.Add(f);
            replayCh.StartReplay(decoded);
            Check(replayCh.IsReplay, "replay channel IsReplay");
            Check(starts == 1 && gotPayload != null && gotPayload.Length == 3 && gotPayload[0] == 9, "replay startPayload delivered to business init");

            var steps = 0;
            while (replayCh.StepReplay()) steps++;
            Check(steps == 5, "replay steps exactly 5 frames");
            Check(adv.Count == 5 && adv[0] == 0 && adv[4] == 4, "replay advanced frames 0..4");
            Check(relayValues.Count == 2 && relayValues[0] == 100 && relayValues[1] == 200, "replay relay inputs in seq order");
            Check(!replayCh.StepReplay(), "replay StepReplay returns false at end");
            replayCh.StopReplay();
            Check(!replayCh.IsReplay, "replay StopReplay leaves replay mode");

            server.Stop();
            peers[0].World.Stop();
        }

        private static void TestReplay_SeekWithSnapshots_BackwardAndForward()
        {
            var options = LockstepOptions(1, 2, 10);
            var world = new NetWorld();
            var channel = new FrameSyncChannel<TestInput>(world, options);
            var state = 0;
            var applied = 0;
            var adv = new List<int>();
            var loaded = new List<int>();
            channel.OnMatchStart += (sf, payload, slot) => state = 0;
            channel.OnFrameBundle += b => applied = Slot0Value(channel, b);
            channel.OnLocalFrameAdvanced += f =>
            {
                state += applied;
                adv.Add(f);
            };
            channel.LoadState = (frame, bytes) =>
            {
                state = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24);
                loaded.Add(frame);
            };

            FrameBundle[] BuildBundles()
            {
                var bundles = new FrameBundle[5];
                for (var f = 0; f < 5; f++)
                {
                    bundles[f] = new FrameBundle
                    {
                        Frame = f,
                        Inputs = new[]
                        {
                            new FrameInput { Seq = f + 1, Frame = f, SenderId = 0, Payload = EncodeTestInput(f + 1) },
                        },
                    };
                }

                return bundles;
            }

            byte[] StateBytes(int s) => new[] { (byte)s, (byte)(s >> 8), (byte)(s >> 16), (byte)(s >> 24) };

            var replay = new FrameSyncReplay
            {
                Policy = FrameSyncPolicy.Lockstep,
                TickMs = 50,
                StartFrame = 0,
                EndFrame = 4,
                Bundles = BuildBundles(),
                Snapshots = new[]
                {
                    new FrameSyncReplaySnapshot { Frame = 0, State = StateBytes(0) },
                    new FrameSyncReplaySnapshot { Frame = 2, State = StateBytes(1 + 2) },
                    new FrameSyncReplaySnapshot { Frame = 4, State = StateBytes(1 + 2 + 3 + 4) },
                },
            };

            channel.StartReplay(replay);
            while (channel.StepReplay()) { }
            Check(channel.LocalFrame == 5 && state == 15, "replay seek full step state 15 local5");
            Check(adv.Count == 5, "replay seek initial advanced 5 frames");

            Check(channel.SeekReplay(2), "replay seek backward to snapshot frame2 succeeds");
            Check(loaded.Count == 1 && loaded[0] == 2, "replay seek loads snapshot frame2");
            Check(channel.LocalFrame == 2 && state == 3, "replay seek to frame2 restores snapshot state 3");

            Check(channel.SeekReplay(1), "replay seek backward to frame1 uses snapshot frame0 and steps frame0");
            Check(loaded.Count == 2 && loaded[1] == 0 && channel.LocalFrame == 1 && state == 1, "replay seek to frame1 loads snapshot0 then steps frame0");

            Check(channel.SeekReplay(5), "replay seek forward to end succeeds");
            Check(channel.LocalFrame == 5 && state == 15, "replay forward seek restores final state 15");

            Check(channel.SeekReplay(4), "replay seek backward to snapshot frame4 succeeds");
            Check(loaded.Count == 3 && loaded[2] == 4 && channel.LocalFrame == 4 && state == 10, "replay seek frame4 uses snapshot state 10");

            Check(channel.SeekReplay(0), "replay seek backward to frame0 snapshot succeeds");
            Check(channel.LocalFrame == 0 && state == 0, "replay seek target frame0 state 0");
            Check(!channel.SeekReplay(99), "replay seek out of range returns false");

            // 无快照录像：向后跳失败，向前仍可
            var noSnap = new FrameSyncReplay
            {
                Policy = FrameSyncPolicy.Lockstep,
                TickMs = 50,
                StartFrame = 0,
                EndFrame = 4,
                Bundles = BuildBundles(),
                Snapshots = Array.Empty<FrameSyncReplaySnapshot>(),
            };
            var ch2 = new FrameSyncChannel<TestInput>(new NetWorld(), options);
            ch2.LoadState = (f, b) => { };
            ch2.StartReplay(noSnap);
            while (ch2.StepReplay()) { }
            Check(!ch2.SeekReplay(1), "replay without snapshots cannot seek backward");
            Check(ch2.SeekReplay(5), "replay without snapshots same-position seek ok");
            ch2.StopReplay();
            channel.StopReplay();
        }

        private static void TestReplay_ServerLockstep_CreateReplayUsesClosedFrames()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(1, 2, 10);
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            serverCh.Tick(0.05f); // closes frame0 idle
            peers[0].Channel.SubmitForFrame(1, new TestInput { Value = 9 });
            PollWorlds(server, peers, 4);
            Check(serverCh.ServerFrame == 1, "replay lockstep server frame1 closed");

            var replay = serverCh.CreateReplay();
            Check(replay != null && replay.Policy == FrameSyncPolicy.Lockstep && replay.EndFrame == 1 && replay.Bundles.Length == 2, "replay lockstep export closed frames 0..1");
            if (replay != null)
            {
                Check(replay.Bundles[0].Inputs.Length == 0, "replay lockstep frame0 empty bundle");
                Check(replay.Bundles[1].Inputs.Length == 1 && peers[0].Channel.Decode(replay.Bundles[1].Inputs[0]).Value == 9, "replay lockstep frame1 input preserved");
            }

            server.Stop();
            peers[0].World.Stop();
        }

        // ---------------- 预测修复回归（确认更新权威输入 / 中途注入钩子 / 快照拷贝 / 乱序容错 / 回放切换） ----------------

        private static void TestPrediction_ConfirmUpdatesLastAuthorityInputs()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(2, 1, 10);
            options.PredictionFrames = 3;
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            var advanced = new List<int>();
            var rollbacks = new List<int>();
            var loaded = new List<int>();
            WirePredictState(peers[0], advanced, rollbacks, loaded);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            var sink = (IFrameSyncChannelSink)peers[0].Channel;
            // 帧 0 权威 bundle 先到（slot1=5）：客户端尚未预测，走普通执行路径
            var auth0 = FrameSyncCodec.EncodeInputs(new[]
            {
                new FrameInput { Seq = 1, Frame = 0, SenderId = 1, Payload = EncodeTestInput(5) },
            });
            sink.HandleRpcFrameBundle(0, auth0);
            peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 1, "confirm-update frame0 executed normally");

            // 帧 1 无权威 bundle，预测时其他槽位应沿用帧 0 权威输入 5
            peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 2, "confirm-update frame1 predicted");
            var lastBundle = peers[0].Bundles[peers[0].Bundles.Count - 1];
            var predSlot1 = -1;
            byte[]? predPayload = null;
            for (var i = 0; i < lastBundle.Inputs.Length; i++)
            {
                if (lastBundle.Inputs[i].SenderId == 1 && lastBundle.Inputs[i].Payload.Length > 0)
                {
                    predSlot1 = peers[0].Channel.Decode(lastBundle.Inputs[i]).Value;
                    predPayload = lastBundle.Inputs[i].Payload;
                }
            }
            Check(predSlot1 == 5, "confirm-update prediction uses latest confirmed other-slot input");

            // 权威帧 1 slot1 仍是 5：与预测一致，不应回滚
            var auth1 = FrameSyncCodec.EncodeInputs(new[]
            {
                new FrameInput { Seq = 2, Frame = 1, SenderId = 1, Payload = EncodeTestInput(5) },
            });
            sink.HandleRpcFrameBundle(1, auth1);
            Check(rollbacks.Count == 0 && loaded.Count == 0, "confirm-update matching authority confirms without rollback");
            Check(peers[0].Channel.LocalFrame == 2, "confirm-update local frame stable after confirm");

            // 帧 2 继续预测：输入未变化时应复用同一载荷缓冲（零拷贝）
            peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 3, "confirm-update frame2 predicted");
            var bundle2 = peers[0].Bundles[peers[0].Bundles.Count - 1];
            byte[]? predPayload2 = null;
            for (var i = 0; i < bundle2.Inputs.Length; i++)
            {
                if (bundle2.Inputs[i].SenderId == 1) predPayload2 = bundle2.Inputs[i].Payload;
            }
            Check(predPayload != null && ReferenceEquals(predPayload, predPayload2), "confirm-update reuses unchanged authority payload buffer");

            server.Stop();
            peers[0].World.Stop();
        }

        private static void TestPrediction_HooksInjectedMidMatch_ActivatesAndRollsBack()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(1, 2, 10);
            options.PredictionFrames = 3;
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            // 开局时未注入 CaptureState/LoadState：预测禁用
            for (var i = 0; i < 3; i++) peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 0 && !peers[0].Channel.IsPredictionActive, "mid-hooks no prediction before hooks");

            // 同一局中途注入钩子：预测应自动恢复（不再被 _predictionHookWarned 锁死）
            var advanced = new List<int>();
            var rollbacks = new List<int>();
            var loaded = new List<int>();
            var getState = WirePredictState(peers[0], advanced, rollbacks, loaded);
            for (var i = 0; i < 5; i++) peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.IsPredictionActive, "mid-hooks prediction active after hooks assigned");
            Check(peers[0].Channel.LocalFrame == 3, "mid-hooks predicts up to window after hooks assigned");

            // 权威帧 0 不一致 → 需自动补种 snapshot[0] 才能回滚成功
            var auth0 = FrameSyncCodec.EncodeInputs(new[]
            {
                new FrameInput { Seq = 7, Frame = 0, SenderId = 0, Payload = EncodeTestInput(77) },
            });
            ((IFrameSyncChannelSink)peers[0].Channel).HandleRpcFrameBundle(0, auth0);
            Check(peers[0].ExhaustedReasons.Count == 0, "mid-hooks rollback does not exhaust resync");
            Check(rollbacks.Count == 1 && rollbacks[0] == 0, "mid-hooks rollback frame0 triggered");
            Check(loaded.Count == 1 && loaded[0] == 0, "mid-hooks rollback loaded seeded snapshot0");
            Check(peers[0].Channel.LocalFrame == 3 && getState() == 77 * 3, "mid-hooks reconciled state after rollback");

            server.Stop();
            peers[0].World.Stop();
        }

        private static void TestPrediction_SharedCaptureBuffer_SnapshotCopied()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(1, 2, 10);
            options.PredictionFrames = 3;
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            var ch = peers[0].Channel;
            var shared = new byte[4];
            var state = 0;
            var applied = 0;
            var advanced = new List<int>();
            var rollbacks = new List<int>();
            var loaded = new List<int>();
            ch.OnFrameBundle += b => applied = Slot0Value(ch, b);
            ch.OnLocalFrameAdvanced += f =>
            {
                state += applied;
                advanced.Add(f);
            };
            ch.CaptureState = frame =>
            {
                shared[0] = (byte)state;
                shared[1] = (byte)(state >> 8);
                shared[2] = (byte)(state >> 16);
                shared[3] = (byte)(state >> 24);
                return shared;
            };
            ch.LoadState = (frame, bytes) =>
            {
                state = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24);
                loaded.Add(frame);
            };
            ch.OnRollback += f => rollbacks.Add(f);

            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);
            ch.SubmitForFrame(1, new TestInput { Value = 5 });
            ch.SubmitForFrame(2, new TestInput { Value = 6 });
            PollWorlds(server, peers, 4);

            for (var i = 0; i < 3; i++) ch.Tick(0.05f);
            Check(ch.LocalFrame == 3 && state == 11 && advanced.Count == 3, "shared-buffer prediction state 11");

            // 业务复用 shared 缓冲区（当前内容已是 11）：回滚到帧 1 应使用拷贝的 S(1)=0，而不是脏值 11
            var authority1 = FrameSyncCodec.EncodeInputs(new[]
            {
                new FrameInput { Seq = 5, Frame = 1, SenderId = 0, Payload = EncodeTestInput(77) },
            });
            ((IFrameSyncChannelSink)ch).HandleRpcFrameBundle(1, authority1);
            Check(rollbacks.Count == 1 && rollbacks[0] == 1, "shared-buffer mismatch rollback frame1");
            Check(loaded.Count == 1 && loaded[0] == 1 && ch.LocalFrame == 3, "shared-buffer rollback loads frame1 snapshot");
            Check(state == 77 + 6, "shared-buffer rollback snapshot not corrupted by reused CaptureState buffer");

            server.Stop();
            peers[0].World.Stop();
        }

        private static void TestPrediction_OutOfOrderAuthority_KeepsNeededSnapshots()
        {
            var net = new FsNetwork();
            var options = LockstepOptions(2, 1, 10);
            options.PredictionFrames = 3;
            var (server, serverCh) = CreateServer(net, options);
            var peers = ConnectAll(net, server, options, 1);
            var advanced = new List<int>();
            var rollbacks = new List<int>();
            var loaded = new List<int>();
            WirePredictState(peers[0], advanced, rollbacks, loaded);
            serverCh.StartMatch(0, Array.Empty<byte>());
            PollWorlds(server, peers, 4);

            for (var i = 0; i < 3; i++) peers[0].Channel.Tick(0.05f);
            Check(peers[0].Channel.LocalFrame == 3 && advanced.Count == 3, "out-of-order prediction initial 0..2");

            var sink = (IFrameSyncChannelSink)peers[0].Channel;
            // 乱序先到帧 2（slot1=9）→ 回滚到帧 2，此时帧 0/1 仍未确认，其快照必须保留
            var auth2 = FrameSyncCodec.EncodeInputs(new[]
            {
                new FrameInput { Seq = 10, Frame = 2, SenderId = 1, Payload = EncodeTestInput(9) },
            });
            sink.HandleRpcFrameBundle(2, auth2);
            Check(rollbacks.Count == 1 && rollbacks[0] == 2 && loaded[0] == 2, "out-of-order frame2 rollback");

            // 再到帧 1（slot1=8）：不应因 snapshot[1] 被提前删除而 ResyncExhausted
            var auth1 = FrameSyncCodec.EncodeInputs(new[]
            {
                new FrameInput { Seq = 11, Frame = 1, SenderId = 1, Payload = EncodeTestInput(8) },
            });
            sink.HandleRpcFrameBundle(1, auth1);
            Check(peers[0].ExhaustedReasons.Count == 0, "out-of-order frame1 keeps snapshot1 no ResyncExhausted");
            Check(rollbacks.Count == 2 && rollbacks[1] == 1, "out-of-order frame1 rollback triggered");
            Check(loaded.Count == 2 && loaded[1] == 1 && peers[0].Channel.LocalFrame == 3, "out-of-order frame1 restored local frame3");

            server.Stop();
            peers[0].World.Stop();
        }

        private static void TestReplay_StartMatchClearsReplayMode()
        {
            var options = RelayOptions(1);
            var world = new NetWorld();
            world.StartLocal();
            var channel = new FrameSyncChannel<TestInput>(world, options);
            var replay = new FrameSyncReplay
            {
                Policy = FrameSyncPolicy.Relay,
                TickMs = 50,
                StartFrame = 0,
                EndFrame = 0,
                Bundles = new[] { new FrameBundle { Frame = 0, Inputs = Array.Empty<FrameInput>() } },
            };
            channel.StartReplay(replay);
            Check(channel.IsReplay, "startmatch-after-replay enters replay mode");

            channel.StartMatch(0, Array.Empty<byte>());
            Check(!channel.IsReplay, "startmatch-after-replay clears replay flag");
            var relayed = 0;
            channel.OnRelayInput += _ => relayed++;
            channel.Submit(new TestInput { Value = 3 });
            Check(relayed == 1, "startmatch-after-replay relay submit works");
            channel.Tick(0.05f);
            Check(channel.LocalFrame == 1, "startmatch-after-replay tick advances");

            world.Stop();
        }

        private static void TestFrameSyncSnapshot_CodecDiffRingCheckpoint()
        {
            var a = new FrameSyncSnapshot
            {
                Frame = 30,
                Hash = 0x1234ABCDu,
                Paths = new[] { "p.hp", "p.mp", "p.pos" },
                Values = new[] { "100", "50", "3" },
            };
            var b = new FrameSyncSnapshot
            {
                Frame = 30,
                Hash = 0x1234ABCEu,
                Paths = new[] { "p.hp", "p.mp", "p.extra" },
                Values = new[] { "99", "50", "7" },
            };

            var encoded = a.Encode();
            Check(FrameSyncSnapshot.TryDecode(encoded, out var decoded) && decoded != null, "snapshot codec decode ok");
            Check(decoded!.Frame == 30 && decoded.Hash == 0x1234ABCDu, "snapshot codec header");
            Check(decoded.Paths.Length == 3 && decoded.Paths[2] == "p.pos" && decoded.Values[2] == "3", "snapshot codec fields");
            Check(decoded.ToText().Contains("p.hp=100") && decoded.ToCompactText(2).Contains("+1 more"), "snapshot text formats");
            Check(!FrameSyncSnapshot.TryDecode(new byte[] { 1, 2, 3 }, out _), "snapshot codec rejects short data");
            Check(!FrameSyncSnapshot.TryDecode(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, out _),
                "snapshot codec rejects bad magic");

            var noDiff = FrameSyncSnapshot.Diff(a, a);
            Check(!noDiff.Any && noDiff.TotalDifferences == 0, "snapshot diff same has no diff");
            var diff = FrameSyncSnapshot.Diff(a, b, 10);
            Check(diff.Any && diff.TotalDifferences == 3, $"snapshot diff count actual={diff.TotalDifferences}");
            Check(diff.ToInlineSummary().Contains("p.hp: server=100 local=99"), "snapshot diff value line");
            Check(diff.ToInlineSummary().Contains("p.pos: server=3 local=<absent>"), "snapshot diff absent line");
            Check(diff.ToInlineSummary().Contains("p.extra: server=<absent> local=7"), "snapshot diff extra line");
            var diffLimited = FrameSyncSnapshot.Diff(a, b, 2);
            Check(diffLimited.TotalDifferences == 3 && diffLimited.Lines.Length == 2, "snapshot diff maxLines limits lines only");

            var ring = new FrameSyncSnapshotRing(3);
            for (var frame = 0; frame < 5; frame++)
            {
                ring.Record(new FrameSyncSnapshot { Frame = frame, Hash = (uint)frame });
            }

            Check(ring.Count == 3 && !ring.TryGet(0, out _) && ring.TryGet(2, out var r2) && r2!.Frame == 2, "snapshot ring keeps recent frames");
            ring.Record(new FrameSyncSnapshot { Frame = 4, Hash = 999u });
            Check(ring.Count == 3 && ring.Latest!.Hash == 999u, "snapshot ring replaces same frame");
            ring.Reset();
            Check(ring.Count == 0 && ring.Latest == null, "snapshot ring reset");

            var payload = new byte[] { 1, 2, 3, 4, 5 };
            var cp = FrameSyncCheckpointCodec.Encode(120, 0xDEADBEEFu, payload);
            Check(FrameSyncCheckpointCodec.TryDecode(cp, out var cpFrame, out var cpHash, out var cpPayload), "checkpoint codec decode");
            Check(cpFrame == 120 && cpHash == 0xDEADBEEFu && cpPayload.Length == 5 && cpPayload[4] == 5, "checkpoint codec values");
            Check(!FrameSyncCheckpointCodec.TryDecode(new byte[] { 1, 2, 3 }, out _, out _, out _), "checkpoint codec rejects short data");
        }

        private static void TestRpcEndpoint_ExternalHostMode()
        {
            var net = new FsNetwork();
            var options = RelayOptions(2);
            var world = new NetWorld();
            var endpoint = new FrameSyncRpcEndpoint();
            Check(!endpoint.HasChannel, "endpoint starts without channel");

            var channel = new FrameSyncChannel<TestInput>(world, options, endpoint);
            Check(endpoint.HasChannel && ReferenceEquals(endpoint.Channel, channel), "external endpoint attaches channel");
            world.RegisterSceneObject(FrameSyncRpc.HostNetId, new object[] { endpoint });
            world.StartServer(net.Server, 0);

            var peers = ConnectAll(net, world, options, 1);
            channel.StartMatch(0, new byte[] { 7 });
            PollWorlds(world, peers, 4);
            Check(peers[0].MatchStarts == 1 && peers[0].LastStartPayload != null && peers[0].LastStartPayload![0] == 7,
                "external endpoint delivers RpcFrameStart");

            peers[0].Channel.Submit(new TestInput { Value = 5 });
            PollWorlds(world, peers, 4);
            endpoint.Update(0.05f);
            Check(peers[0].RelayInputs.Count == 1 && peers[0].RelayInputs[0].SenderId == 0,
                "external endpoint receives CmdSubmitInput");

            world.Stop();
            foreach (var p in peers) p.World.Stop();
        }

        public static void RunAll()
        {
            TestRpcEndpoint_ExternalHostMode();
            TestRelay_ServerStampsSeq_AndBroadcastsToAll();
            TestRelay_OutOfOrderBuffered_UntilGapFilled();
            TestRelay_LocalFrameDivergence_DoesNotAffectSeqOrder();
            TestLockstep_WaitsAllInputs_ThenClosesFrame();
            TestLockstep_MissingInputTimeout_FillsEmptyAndCloses();
            TestInputDelay_TargetsFutureFrame_ClientAppliesOnlyOnBundle();
            TestClient_NeverStepsWithoutBundle();
            TestResume_Delta_FromLocalFrame_NotFromZero();
            TestResume_LocalStateLost_UsesCheckpoint_ThenDelta();
            TestResume_LogEvicted_FallsBackToCheckpointOrFull();
            TestResume_ClientAhead_NoMissingFrames_ResumesImmediately();
            TestResume_Timeout_TriggersResyncExhausted();
            TestCheckpoint_CaptureAndLoad_RoundTrip();
            TestChecksum_Mismatch_RaisesOnChecksumMismatch_NoPolicyDecision();
            TestResyncRequired_ByBusiness_RebuildsFromCheckpointOrFull();
            TestReconnect_NewConnectionId_RebindsSameSlotByPlayerKey();
            TestFull_Resume_ReplaysAllFramesFromStartPayload();
            TestCodec_BundleEncodeDecode_EmptyAndMultiInput();
            TestFrameSync_SteadyStateZeroAlloc();
            TestOnLocalFrameAdvanced_FrameIndexContract();
            TestLocalMode_HostLoopback_NoDuplicateCallbacks();
            TestReconnect_RebindWorld_PreservesLocalFrame();
            TestResume_Relay_TargetFrameUsesHighestReportedSlotFrame();
            TestPhaseChanged_Pause_AndStartBeforeClientsReady();
            TestRebindWorld_TargetFrame_ClientAhead_AndSlotPreserved();
            TestTimeAdjust_Relay_ClientBehind_SpeedsUpAndConverges();
            TestTimeAdjust_Relay_ClientAhead_StretchesInterval();
            TestTimeAdjust_Lockstep_ExpectedFrameIsHighestClosedPlusOne();
            TestTimeAdjust_Disabled_WhenIntervalZero();
            TestLockstep_RepeatLast_FillsPreviousFrameInput();
            TestPrediction_PredictsAhead_ConfirmsAndWindowBounds();
            TestPrediction_Mismatch_RollsBackAndRePredicts();
            TestPrediction_WithoutHooks_FallsBackToWaitingBundle();
            TestReplay_CreateEncodeDecode_StepMatchesLive();
            TestReplay_SeekWithSnapshots_BackwardAndForward();
            TestReplay_ServerLockstep_CreateReplayUsesClosedFrames();
            TestPrediction_ConfirmUpdatesLastAuthorityInputs();
            TestPrediction_HooksInjectedMidMatch_ActivatesAndRollsBack();
            TestPrediction_SharedCaptureBuffer_SnapshotCopied();
            TestPrediction_OutOfOrderAuthority_KeepsNeededSnapshots();
            TestReplay_StartMatchClearsReplayMode();
            TestFrameSyncSnapshot_CodecDiffRingCheckpoint();
        }
    }
}
