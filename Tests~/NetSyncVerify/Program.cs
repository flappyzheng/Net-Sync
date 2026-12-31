#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using NetSync;

namespace NetSyncVerify
{
    public sealed partial class GeneratedPlayer : INetLifecycle
    {
        [SyncVar(hook = nameof(OnHp))]
        public int Hp = 100;

        [SyncVar]
        public string Name = "g";

        [SyncVar]
        public readonly NetList<int> Items = new NetList<int>();

        [SyncVar]
        public TestPos Pos = new TestPos { X = 1, Y = 2, Tag = 3L };

        public int HookCalls;
        public int LastOld;
        public int LastNew;
        public int Commands;
        public int LastSender = -9;
        public string? LastNotice;
        public int LastSecret;
        public int StartedServer;
        public int StartedClient;

        public void OnStartServer() => StartedServer++;
        public void OnStartClient() => StartedClient++;
        public void OnStopServer() { }
        public void OnStopClient() { }

        private void OnHp(int oldValue, int newValue)
        {
            HookCalls++;
            LastOld = oldValue;
            LastNew = newValue;
        }

        [Command(requiresAuthority = false)]
        public void CmdHit(int amount, System.Int32[] extras, NetConnection? sender = null)
        {
            Commands++;
            LastSender = sender != null ? sender.Id : -1;
            Hp -= amount + extras.Length;
        }

        [ClientRpc]
        public void RpcMsg(string text)
        {
            LastNotice = text;
        }

        [TargetRpc]
        public void TargetCode(int code, NetConnection? sender = null)
        {
            LastSecret = code;
        }
    }

    public sealed class TestPlayer : INetLifecycle
    {
        [SyncVar(hook = nameof(OnHpChanged))]
        public int Hp = 100;

        [SyncVar]
        public string Name = "a";

        [SyncVar]
        public readonly NetList<int> Items = new NetList<int>();

        [SyncVar]
        public TestPos Pos = new TestPos { X = 1, Y = 2, Tag = 7L };

        public int HookCalls;
        public int LastOld;
        public int LastNew;
        public int StartedServerCount;
        public int StartedClientCount;

        public int Commands;
        public int LastSenderId = -9;
        public int ServerOnlyCalls;
        public int ClientOnlyCalls;
        public long BigSum;
        public readonly List<string> Notices = new List<string>();
        public readonly List<int> Secrets = new List<int>();

        public void OnStartServer() => StartedServerCount++;
        public void OnStartClient() => StartedClientCount++;
        public void OnStopServer() { }
        public void OnStopClient() { }

        private void OnHpChanged(int oldValue, int newValue)
        {
            HookCalls++;
            LastOld = oldValue;
            LastNew = newValue;
        }

        [Command(requiresAuthority = false)]
        public void CmdDamage(int amount, NetConnection? sender = null)
        {
            Commands++;
            LastSenderId = sender != null ? sender.Id : -1;
            Hp -= amount;
        }

        [Command(requiresAuthority = true)]
        public void CmdOwnerOnly(NetConnection? sender = null)
        {
            Commands++;
        }

        [Command(requiresAuthority = false)]
        public void CmdBig(int[] values, NetConnection? sender = null)
        {
            long sum = 0;
            for (var i = 0; i < values.Length; i++) sum += values[i];
            BigSum = sum;
        }

        [ClientRpc]
        public void RpcNotice(string text)
        {
            Notices.Add(text);
        }

        [TargetRpc]
        public void TargetSecret(int code)
        {
            Secrets.Add(code);
        }

        [Server]
        public void ServerOnly()
        {
            ServerOnlyCalls++;
        }

        [Client]
        public void ClientOnly()
        {
            ClientOnlyCalls++;
        }
    }

    [Serializable]
    public struct TestPos
    {
        public int X;
        public int Y;
        public long Tag;
    }

    public sealed class TestMob
    {
        [SyncVar] public int MobHp = 50;
        public int ClientStarted;
        public int ClientStopped;
    }

    // ---------------- 进程内回环传输 ----------------

    public sealed class LoopbackNet
    {
        private readonly Queue<Action> _serverEvents = new Queue<Action>();
        private readonly Queue<Action> _clientEvents = new Queue<Action>();
        public readonly LoopbackServer Server;
        public readonly LoopbackClient Client;
        public int NextConnId = 1;

        public LoopbackNet()
        {
            Server = new LoopbackServer(this);
            Client = new LoopbackClient(this);
        }

        public void EnqueueServer(Action action) => _serverEvents.Enqueue(action);
        public void EnqueueClient(Action action) => _clientEvents.Enqueue(action);

        public void DrainServer()
        {
            while (_serverEvents.Count > 0) _serverEvents.Dequeue()();
        }

        public void DrainClient()
        {
            while (_clientEvents.Count > 0) _clientEvents.Dequeue()();
        }
    }

    public sealed class LoopbackServer : INetTransport
    {
        private readonly LoopbackNet _net;
        private int _connId;

        public LoopbackServer(LoopbackNet net) => _net = net;

        public event Action<int>? ClientConnected;
        public event Action<int>? ClientDisconnected;
        public event Action<int, byte[]>? DataReceived;

        public bool IsServerActive { get; private set; }
        public bool IsClientActive => false;
        public bool IsClientConnected => false;

        public void StartServer(int port)
        {
            IsServerActive = true;
        }

        public void StartClient(string host, int port) { }
        public void Stop() => IsServerActive = false;

        public void SendToClient(int connectionId, byte[] payload)
        {
            if (connectionId != _connId) return;
            _net.EnqueueClient(() => _net.Client.RaiseData(payload));
        }

        public void SendToServer(byte[] payload) { }

        public void Poll() => _net.DrainServer();

        internal void ConnectClient()
        {
            _connId = _net.NextConnId++;
            _net.EnqueueServer(() => ClientConnected?.Invoke(_connId));
        }

        internal void ReceiveFromClient(byte[] payload)
        {
            var id = _connId;
            _net.EnqueueServer(() => DataReceived?.Invoke(id, payload));
        }
    }

    public sealed class LoopbackClient : INetTransport
    {
        private readonly LoopbackNet _net;
        public readonly List<(int code, byte[] payload)> Log = new List<(int, byte[])>();
        public LoopbackClient(LoopbackNet net) => _net = net;

        public event Action<int>? ClientConnected;
        public event Action<int>? ClientDisconnected;
        public event Action<int, byte[]>? DataReceived;

        public bool IsServerActive => false;
        public bool IsClientActive { get; private set; }
        public bool IsClientConnected { get; private set; }

        public void StartServer(int port) { }

        public void StartClient(string host, int port)
        {
            IsClientActive = true;
            IsClientConnected = true;
            _net.Server.ConnectClient();
        }

        public void Stop()
        {
            IsClientActive = false;
            IsClientConnected = false;
        }

        public void SendToClient(int connectionId, byte[] payload) { }

        public void SendToServer(byte[] payload)
        {
            var copy = new byte[payload.Length];
            Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);
            _net.Server.ReceiveFromClient(copy);
        }

        public void Poll() => _net.DrainClient();

        internal void RaiseData(byte[] payload)
        {
            Log.Add((1, payload));
            DataReceived?.Invoke(0, payload);
        }
    }

    public static class Program
    {
        internal static int _passed;
        internal static int _failed;

        internal static void Check(bool condition, string name)
        {
            if (condition)
            {
                _passed++;
            }
            else
            {
                _failed++;
                Console.WriteLine("FAIL: " + name);
            }
        }

        private static void TickBoth(NetWorld server, NetWorld client, int times = 2)
        {
            for (var i = 0; i < times; i++)
            {
                server.Tick(0.05);
                client.Tick(0.05);
            }
        }

        public static int Main()
        {
            NetLog.Warning = m => { };
            NetLog.Error = m => Console.WriteLine("NETERROR: " + m);

            TestSerializer();
            TestLocalMode();
            TestServerClient();
            TestDynamicSpawn();
            TestGuardsAndAuthority();
            TestClientBroadcaster();
            TestTcpTransport();
            TestTcpTokenValidator();
            TestWebSocketTransport();
            TestWebSocketPathValidator();
            TestKcpTransport();
            TestKcpTokenValidator();
            TestGeneratedPath();
            TestSteadyStateAllocations();
            FrameSyncTests.RunAll();
            DeterminismTests.RunAll();
            NetSyncAnalyzerTests.RunAll();

            Console.WriteLine($"NetSync verify: {_passed} passed, {_failed} failed");
            return _failed == 0 ? 0 : 1;
        }

        private static void TestSerializer()
        {
            var w = new NetWriter();
            w.WriteInt(123456789);
            w.WriteLong(-9876543210123L);
            w.WriteBool(true);
            w.WriteString("你好 RollsRoyce");
            w.WriteString(null);
            w.WriteFloat(1.5f);
            w.WriteDouble(-3.25);
            NetSerializer.Write(w, new[] { 3, 1, 4 }, typeof(int[]));
            NetSerializer.Write(w, new TestPos { X = 5, Y = 6, Tag = 99 }, typeof(TestPos));
            NetSerializer.Write(w, new NetList<int>(), typeof(NetList<int>));

            var r = new NetReader(w.ToArray());
            Check(r.ReadInt() == 123456789, "int roundtrip");
            Check(r.ReadLong() == -9876543210123L, "long roundtrip");
            Check(r.ReadBool(), "bool roundtrip");
            Check(r.ReadString() == "你好 RollsRoyce", "string unicode");
            Check(r.ReadString() == null, "string null");
            Check(Math.Abs(r.ReadFloat() - 1.5f) < 1e-6, "float roundtrip");
            Check(Math.Abs(r.ReadDouble() + 3.25) < 1e-9, "double roundtrip");
            var arr = (int[])NetSerializer.Read(r, typeof(int[]))!;
            Check(arr.Length == 3 && arr[0] == 3 && arr[2] == 4, "int[] roundtrip");
            var pos = (TestPos)NetSerializer.Read(r, typeof(TestPos))!;
            Check(pos.X == 5 && pos.Y == 6 && pos.Tag == 99L, "struct roundtrip");
            var list = (NetList<int>)NetSerializer.Read(r, typeof(NetList<int>))!;
            Check(list.Count == 0, "empty netlist roundtrip");
            Check(r.Remaining == 0, "serializer consumed all bytes");

            // NetList 写读
            var items = new NetList<int>();
            items.Add(10);
            items.Add(20);
            var w2 = new NetWriter();
            NetSerializer.Write(w2, items, typeof(NetList<int>));
            var back = (NetList<int>)NetSerializer.Read(new NetReader(w2.ToArray()), typeof(NetList<int>))!;
            Check(back.Count == 2 && back[0] == 10 && back[1] == 20, "netlist roundtrip");
        }

        private static void TestLocalMode()
        {
            var world = new NetWorld();
            world.StartLocal();
            var player = new TestPlayer();
            world.RegisterSceneObject(1, new object[] { player });

            Check(world.IsServer && world.IsClient && world.IsHost, "local is host");
            Check(player.StartedServerCount == 1 && player.StartedClientCount == 1, "local lifecycle both called");

            world.SendCommand(player, nameof(TestPlayer.CmdDamage), 10);
            Check(player.Commands == 1 && player.Hp == 90 && player.LastSenderId == 0, "local command direct");
            world.SendClientRpc(player, nameof(TestPlayer.RpcNotice), "local-rpc");
            Check(player.Notices.Count == 1 && player.Notices[0] == "local-rpc", "local client rpc direct");
            world.SendTargetRpc(0, player, nameof(TestPlayer.TargetSecret), 77);
            Check(player.Secrets.Count == 1 && player.Secrets[0] == 77, "local target rpc direct");

            world.Tick(0.05);
            Check(player.HookCalls == 1 && player.LastOld == 100 && player.LastNew == 90, "local syncvar hook old/new");

            world.SendCommand(player, nameof(TestPlayer.CmdDamage), 5);
            world.Tick(0.05);
            Check(player.HookCalls == 2 && player.LastOld == 90 && player.LastNew == 85, "local hook second change");
            world.Stop();
        }

        private static void TestServerClient()
        {
            var loop = new LoopbackNet();
            var server = new NetWorld();
            server.StartServer(loop.Server, 28800);
            var serverPlayer = new TestPlayer();
            server.RegisterSceneObject(1, new object[] { serverPlayer });

            var client = new NetWorld();
            client.StartClient(loop.Client, "127.0.0.1", 28800);
            var clientPlayer = new TestPlayer();
            client.RegisterSceneObject(1, new object[] { clientPlayer });
            Check(!clientPlayer.StartedClientCount.Equals(1), "client not started before spawn msg");

            TickBoth(server, client, 2);
            Check(clientPlayer.StartedClientCount == 1, "client OnStartClient after spawn");
            Check(client.IsClientReady && client.LocalConnectionId == 1, "client ready after assign");

            // SyncVar 变更
            serverPlayer.Hp = 80;
            serverPlayer.Name = "b";
            serverPlayer.Items.Add(1);
            serverPlayer.Items.Add(2);
            serverPlayer.Pos = new TestPos { X = 9, Y = 8, Tag = 1234567890123L };
            TickBoth(server, client, 2);
            Check(clientPlayer.Hp == 80, "syncvar int");
            Check(clientPlayer.Name == "b", "syncvar string");
            Check(clientPlayer.Items.Count == 2 && clientPlayer.Items[0] == 1 && clientPlayer.Items[1] == 2, "syncvar netlist");
            Check(clientPlayer.Pos.X == 9 && clientPlayer.Pos.Tag == 1234567890123L, "syncvar struct");
            Check(clientPlayer.HookCalls == 1 && clientPlayer.LastOld == 100 && clientPlayer.LastNew == 80, "client hook old/new");

            // 列表再次增量修改（原地回填）
            serverPlayer.Items.RemoveAt(0);
            serverPlayer.Items.Add(3);
            TickBoth(server, client, 2);
            Check(clientPlayer.Items.Count == 2 && clientPlayer.Items[0] == 2 && clientPlayer.Items[1] == 3, "netlist in-place update");

            // Command 客户端 → 服务器
            client.SendCommand(clientPlayer, nameof(TestPlayer.CmdDamage), 15);
            TickBoth(server, client, 2);
            Check(serverPlayer.Commands == 1 && serverPlayer.Hp == 65 && serverPlayer.LastSenderId == 1, "command reaches server");
            Check(clientPlayer.Hp == 65, "command result synced back");

            // ClientRpc 服务器 → 客户端
            server.SendClientRpc(serverPlayer, nameof(TestPlayer.RpcNotice), "hello-client");
            TickBoth(server, client, 2);
            Check(clientPlayer.Notices.Count == 1 && clientPlayer.Notices[0] == "hello-client", "client rpc");

            // TargetRpc 定向发送
            server.SendTargetRpc(1, serverPlayer, nameof(TestPlayer.TargetSecret), 42);
            TickBoth(server, client, 2);
            Check(clientPlayer.Secrets.Count == 1 && clientPlayer.Secrets[0] == 42, "target rpc");

            // 服务器对象不应收到客户端 RPC（客户端也不应收到自己的 Command）
            Check(serverPlayer.Notices.Count == 0 && serverPlayer.Secrets.Count == 0, "server does not receive client rpc");
            Check(serverPlayer.Hp == 65, "server state authoritative");

            server.Stop();
            client.Stop();
        }

        private static void TestDynamicSpawn()
        {
            var loop = new LoopbackNet();
            var server = new NetWorld();
            server.StartServer(loop.Server, 28801);
            var serverPlayer = new TestPlayer();
            server.RegisterSceneObject(1, new object[] { serverPlayer });

            var client = new NetWorld();
            var mobs = new Dictionary<uint, TestMob>();
            var despawned = new List<uint>();
            client.PrefabSpawnHandler = (netId, key) =>
            {
                var mob = new TestMob();
                mobs[netId] = mob;
                return new object[] { mob };
            };
            client.PrefabDespawnHandler = netId => despawned.Add(netId);
            client.StartClient(loop.Client, "127.0.0.1", 28801);
            var clientPlayer = new TestPlayer();
            client.RegisterSceneObject(1, new object[] { clientPlayer });

            TickBoth(server, client, 2);

            var serverMob = new TestMob { MobHp = 50 };
            var obj = server.SpawnDynamic("mob", new object[] { serverMob }, 0, 1);
            Check(obj != null && obj.NetId >= 100000, "dynamic netId assigned");
            TickBoth(server, client, 2);
            Check(mobs.Count == 1 && mobs.ContainsKey(obj!.NetId), "client spawned prefab");
            var clientMob = mobs[obj!.NetId];
            Check(clientMob.MobHp == 50, "dynamic initial state");

            serverMob.MobHp = 20;
            TickBoth(server, client, 2);
            Check(clientMob.MobHp == 20, "dynamic syncvar update");

            server.DespawnObject(obj);
            TickBoth(server, client, 2);
            Check(despawned.Count == 1 && despawned[0] == obj.NetId, "client despawned prefab");

            server.Stop();
            client.Stop();
        }

        private static void TestGuardsAndAuthority()
        {
            var loop = new LoopbackNet();
            var server = new NetWorld();
            server.StartServer(loop.Server, 28802);
            var sp = new TestPlayer();
            server.RegisterSceneObject(1, new object[] { sp });

            var client = new NetWorld();
            client.StartClient(loop.Client, "127.0.0.1", 28802);
            var cp = new TestPlayer();
            client.RegisterSceneObject(1, new object[] { cp });
            TickBoth(server, client, 2);

            Check(server.InvokeGuarded(sp, nameof(TestPlayer.ServerOnly)), "server invoke [Server] ok");
            Check(!server.InvokeGuarded(sp, nameof(TestPlayer.ClientOnly)), "server blocked [Client]");
            Check(sp.ServerOnlyCalls == 1 && sp.ClientOnlyCalls == 0, "server guard side effects");

            Check(client.InvokeGuarded(cp, nameof(TestPlayer.ClientOnly)), "client invoke [Client] ok");
            Check(!client.InvokeGuarded(cp, nameof(TestPlayer.ServerOnly)), "client blocked [Server]");
            Check(cp.ClientOnlyCalls == 1 && cp.ServerOnlyCalls == 0, "client guard side effects");

            // requiresAuthority=true 且对象无 owner：服务器拒绝
            client.SendCommand(cp, nameof(TestPlayer.CmdOwnerOnly));
            TickBoth(server, client, 2);
            Check(sp.Commands == 0, "requiresAuthority rejects non-owner");

            server.Stop();
            client.Stop();
        }

        private static int GetFreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static void TestWebSocketTransport()
        {
            var port = GetFreeTcpPort();
            var server = new NetWorld();
            server.StartServer(new WebSocketNetTransport(), port);
            var sp = new TestPlayer();
            server.RegisterSceneObject(1, new object[] { sp });

            var client = new NetWorld();
            client.StartClient(new WebSocketNetTransport(), "127.0.0.1", port);
            var cp = new TestPlayer();
            client.RegisterSceneObject(1, new object[] { cp });

            for (var i = 0; i < 80 && !client.IsClientReady; i++)
            {
                System.Threading.Thread.Sleep(10);
                server.Tick(0.05);
                client.Tick(0.05);
            }

            Check(client.IsClientReady, "ws client ready");
            sp.Hp = 77;
            cp.Hp = 0;
            for (var i = 0; i < 10; i++)
            {
                System.Threading.Thread.Sleep(5);
                server.Tick(0.05);
                client.Tick(0.05);
            }

            Check(cp.Hp == 77, "ws syncvar");

            client.SendCommand(cp, nameof(TestPlayer.CmdDamage), 7);
            for (var i = 0; i < 10; i++)
            {
                System.Threading.Thread.Sleep(5);
                server.Tick(0.05);
                client.Tick(0.05);
            }

            Check(sp.Commands == 1 && sp.Hp == 70, "ws command");

            server.SendClientRpc(sp, nameof(TestPlayer.RpcNotice), "ws-rpc-你好");
            for (var i = 0; i < 10; i++)
            {
                System.Threading.Thread.Sleep(5);
                server.Tick(0.05);
                client.Tick(0.05);
            }

            Check(cp.Notices.Count == 1 && cp.Notices[0] == "ws-rpc-你好", "ws client rpc unicode");

            // 超过 65535 字节的帧（64 位长度字段）
            var big = new int[20000];
            for (var i = 0; i < big.Length; i++) big[i] = i;
            client.SendCommand(cp, nameof(TestPlayer.CmdBig), (object)big);
            for (var i = 0; i < 20; i++)
            {
                System.Threading.Thread.Sleep(5);
                server.Tick(0.05);
                client.Tick(0.05);
            }

            long expected = 0;
            for (var i = 0; i < big.Length; i++) expected += i;
            Check(sp.BigSum == expected, "ws large frame 64-bit length");

            server.Stop();
            client.Stop();
        }

        private static void TestWebSocketPathValidator()
        {
            var port = GetFreeTcpPort();
            var server = new NetWorld();
            var serverTransport = new WebSocketNetTransport
            {
                HandshakePathValidator = target => target == "/?ticket=ok" ? null : "bad ticket",
            };
            server.StartServer(serverTransport, port);
            var sp = new TestPlayer();
            server.RegisterSceneObject(1, new object[] { sp });

            var good = new NetWorld();
            good.StartClient(new WebSocketNetTransport { Path = "/?ticket=ok" }, "127.0.0.1", port);
            var gp = new TestPlayer();
            good.RegisterSceneObject(1, new object[] { gp });

            for (var i = 0; i < 80 && !good.IsClientReady; i++)
            {
                System.Threading.Thread.Sleep(10);
                server.Tick(0.05);
                good.Tick(0.05);
            }

            Check(good.IsClientReady, "ws path validator accepts valid ticket");

            var bad = new NetWorld();
            bad.StartClient(new WebSocketNetTransport { Path = "/?ticket=bad" }, "127.0.0.1", port);
            var bp = new TestPlayer();
            bad.RegisterSceneObject(1, new object[] { bp });

            for (var i = 0; i < 20; i++)
            {
                System.Threading.Thread.Sleep(10);
                server.Tick(0.05);
                bad.Tick(0.05);
            }

            Check(!bad.IsClientReady, "ws path validator rejects invalid ticket");

            server.Stop();
            good.Stop();
            bad.Stop();
        }

        private static void TestGeneratedPath()
        {
            var probe = new GeneratedPlayer();
            Check(probe is INetSyncGenerated, "source generator applied to partial class");

            // Local
            var local = new NetWorld();
            local.StartLocal();
            var lp = new GeneratedPlayer();
            local.RegisterSceneObject(1, new object[] { lp });
            local.SendCommand(lp, nameof(GeneratedPlayer.CmdHit), 10, new[] { 1, 2 });
            Check(lp.Commands == 1 && lp.Hp == 88 && lp.LastSender == 0, "generated local command");
            local.Tick(0.05);
            Check(lp.HookCalls == 1 && lp.LastOld == 100 && lp.LastNew == 88, "generated local hook from previous state");
            local.SendClientRpc(lp, nameof(GeneratedPlayer.RpcMsg), "gen-local");
            Check(lp.LastNotice == "gen-local", "generated local client rpc");
            local.SendTargetRpc(0, lp, nameof(GeneratedPlayer.TargetCode), 9);
            Check(lp.LastSecret == 9, "generated local target rpc");
            local.Stop();

            // Server + Client
            var loop = new LoopbackNet();
            var server = new NetWorld();
            server.StartServer(loop.Server, 28810);
            var sp = new GeneratedPlayer();
            server.RegisterSceneObject(1, new object[] { sp });
            var client = new NetWorld();
            client.StartClient(loop.Client, "127.0.0.1", 28810);
            var cp = new GeneratedPlayer();
            client.RegisterSceneObject(1, new object[] { cp });
            TickBoth(server, client, 2);

            sp.Hp = 55;
            sp.Name = "gen-sync";
            sp.Items.Add(3);
            sp.Items.Add(4);
            sp.Pos = new TestPos { X = 7, Y = 8, Tag = 9L };
            TickBoth(server, client, 2);
            Check(cp.Hp == 55 && cp.Name == "gen-sync" && cp.Items.Count == 2 && cp.Pos.Tag == 9L, "generated syncvar apply");
            Check(cp.HookCalls == 1 && cp.LastOld == 100 && cp.LastNew == 55, "generated client hook");

            sp.Items.RemoveAt(0);
            TickBoth(server, client, 2);
            Check(cp.Items.Count == 1 && cp.Items[0] == 4, "generated netlist in-place");

            client.SendCommand(cp, nameof(GeneratedPlayer.CmdHit), 5, new[] { 1 });
            TickBoth(server, client, 2);
            Check(sp.Commands == 1 && sp.Hp == 49 && sp.LastSender == 1, "generated command rpc");
            Check(cp.Hp == 49 && cp.HookCalls == 2 && cp.LastOld == 55 && cp.LastNew == 49, "generated command synced back");

            server.SendClientRpc(sp, nameof(GeneratedPlayer.RpcMsg), "gen-rpc");
            server.SendTargetRpc(1, sp, nameof(GeneratedPlayer.TargetCode), 123);
            TickBoth(server, client, 2);
            Check(cp.LastNotice == "gen-rpc" && cp.LastSecret == 123, "generated client/target rpc");

            server.Stop();
            client.Stop();
            local.Stop();
        }

        private static void TestSteadyStateAllocations()
        {
            var loop = new LoopbackNet();
            var server = new NetWorld();
            server.StartServer(loop.Server, 28820);
            var sp = new GeneratedPlayer();
            server.RegisterSceneObject(1, new object[] { sp });
            var client = new NetWorld();
            client.StartClient(loop.Client, "127.0.0.1", 28820);
            var cp = new GeneratedPlayer();
            client.RegisterSceneObject(1, new object[] { cp });
            TickBoth(server, client, 4);

            // warm up JIT / caches
            for (var i = 0; i < 200; i++)
            {
                server.Tick(0.05);
                client.Tick(0.05);
            }

            var before = GC.GetAllocatedBytesForCurrentThread();
            const int iterations = 2000;
            for (var i = 0; i < iterations; i++)
            {
                server.Tick(0.05);
                client.Tick(0.05);
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"[perf] steady state {iterations} ticks (server+client) allocated={allocated} bytes");
            Check(allocated == 0, "steady state tick zero allocation (generated path)");

            // change path still works
            sp.Hp = 33;
            sp.Items.Add(9);
            sp.Pos = new TestPos { X = 2, Y = 3, Tag = 4L };
            TickBoth(server, client, 2);
            Check(cp.Hp == 33 && cp.IterationsSafeItems(), "steady state then change sync");
            Check(cp.Pos.Tag == 4L && cp.HookCalls >= 1, "steady state struct/hook sync");

            server.Stop();
            client.Stop();
        }

        private static bool IterationsSafeItems(this GeneratedPlayer p)
        {
            return p.Items.Count == 1 && p.Items[0] == 9;
        }

        private sealed class RecordingTransport : INetTransport
        {
            public readonly List<string> Sends = new List<string>();
            public event Action<int>? ClientConnected;
            public event Action<int>? ClientDisconnected { add { } remove { } }
            public event Action<int, byte[]>? DataReceived { add { } remove { } }
            public bool IsServerActive => true;
            public bool IsClientActive => false;
            public bool IsClientConnected => false;
            public void StartServer(int port) { }
            public void StartClient(string host, int port) { }
            public void Stop() { }
            public void SendToClient(int connectionId, byte[] payload) => Sends.Add(connectionId.ToString());
            public void SendToServer(byte[] payload) { }
            public void Poll() { }
            public void Connect(int id) => ClientConnected?.Invoke(id);
        }

        private sealed class BroadcastingTransport : INetTransport, IClientBroadcaster
        {
            public readonly RecordingTransport Inner = new RecordingTransport();
            public event Action<int>? ClientConnected { add => Inner.ClientConnected += value; remove => Inner.ClientConnected -= value; }
            public event Action<int>? ClientDisconnected { add { } remove { } }
            public event Action<int, byte[]>? DataReceived { add { } remove { } }
            public bool IsServerActive => true;
            public bool IsClientActive => false;
            public bool IsClientConnected => false;
            public void StartServer(int port) { }
            public void StartClient(string host, int port) { }
            public void Stop() { }
            public void SendToClient(int connectionId, byte[] payload) => Inner.SendToClient(connectionId, payload);
            public void SendToServer(byte[] payload) { }
            public void Poll() { }
            public void SendToClients(IReadOnlyList<int> ids, byte[] payload) => Inner.Sends.Add("[" + string.Join(",", ids) + "]");
        }

        private static void TestClientBroadcaster()
        {
            List<string> Run(INetTransport transport, RecordingTransport recorder, bool host)
            {
                var world = new NetWorld();
                if (host) world.StartHost(transport, 0);
                else world.StartServer(transport, 0);
                var player = new GeneratedPlayer();
                world.RegisterSceneObject(1, new object[] { player });
                world.SendClientRpc(player, nameof(GeneratedPlayer.RpcMsg), "nobody");
                Check(recorder.Sends.Count == 0, "broadcast without remote connections sends nothing host=" + host);
                recorder.Connect(5);
                recorder.Connect(6);
                recorder.Sends.Clear();
                world.SendClientRpc(player, nameof(GeneratedPlayer.RpcMsg), "hi");
                player.Hp = 1;
                world.Tick(1);
                var sends = new List<string>(recorder.Sends);
                world.Stop();
                return sends;
            }

            var broadcasting = new BroadcastingTransport();
            Check(string.Join(";", Run(broadcasting, broadcasting.Inner, false)) == "[5,6];[5,6]", "broadcaster gets one call per message");
            broadcasting = new BroadcastingTransport();
            Check(string.Join(";", Run(broadcasting, broadcasting.Inner, true)) == "[5,6];[5,6]", "broadcaster excludes the host's local connection");
            var plain = new RecordingTransport();
            Check(string.Join(";", Run(plain, plain, false)) == "5;6;5;6", "transport without the capability still sends one by one");
        }

        private static void TestTcpTransport()
        {
            var port = GetFreeTcpPort();
            var server = new NetWorld();
            server.StartServer(new TcpNetTransport(), port);
            var sp = new TestPlayer();
            server.RegisterSceneObject(1, new object[] { sp });

            var client = new NetWorld();
            client.StartClient(new TcpNetTransport(), "127.0.0.1", port);
            var cp = new TestPlayer();
            client.RegisterSceneObject(1, new object[] { cp });

            // 等待 TCP 握手与 assign 帧
            for (var i = 0; i < 60 && !client.IsClientReady; i++)
            {
                System.Threading.Thread.Sleep(10);
                server.Tick(0.05);
                client.Tick(0.05);
            }

            Check(client.IsClientReady, "tcp client ready");
            sp.Hp = 42;
            cp.Hp = 0;
            for (var i = 0; i < 10; i++)
            {
                System.Threading.Thread.Sleep(5);
                server.Tick(0.05);
                client.Tick(0.05);
            }

            Check(cp.Hp == 42, "tcp syncvar");

            client.SendCommand(cp, nameof(TestPlayer.CmdDamage), 2);
            for (var i = 0; i < 10; i++)
            {
                System.Threading.Thread.Sleep(5);
                server.Tick(0.05);
                client.Tick(0.05);
            }

            Check(sp.Commands == 1 && sp.Hp == 40, "tcp command");

            server.SendClientRpc(sp, nameof(TestPlayer.RpcNotice), "tcp-rpc");
            for (var i = 0; i < 10; i++)
            {
                System.Threading.Thread.Sleep(5);
                server.Tick(0.05);
                client.Tick(0.05);
            }

            Check(cp.Notices.Count == 1 && cp.Notices[0] == "tcp-rpc", "tcp client rpc");

            server.Stop();
            client.Stop();
        }

        private static int GetFreeUdpPort()
        {
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var port = ((IPEndPoint)sock.LocalEndPoint!).Port;
            return port;
        }

        private static void Pump(NetWorld server, NetWorld client, int iterations, int sleepMs = 5, Func<bool>? until = null)
        {
            for (var i = 0; i < iterations; i++)
            {
                if (until != null && until()) return;
                System.Threading.Thread.Sleep(sleepMs);
                server.Tick(0.05);
                client.Tick(0.05);
            }
        }

        private static void TestTcpTokenValidator()
        {
            var port = GetFreeTcpPort();
            var server = new NetWorld();
            var serverTransport = new TcpNetTransport
            {
                HandshakeTokenValidator = token => token == "ok" ? null : "bad token",
            };
            server.StartServer(serverTransport, port);
            var sp = new TestPlayer();
            server.RegisterSceneObject(1, new object[] { sp });

            var good = new NetWorld();
            good.StartClient(new TcpNetTransport { Token = "ok" }, "127.0.0.1", port);
            var gp = new TestPlayer();
            good.RegisterSceneObject(1, new object[] { gp });
            for (var i = 0; i < 80 && !good.IsClientReady; i++)
            {
                System.Threading.Thread.Sleep(10);
                server.Tick(0.05);
                good.Tick(0.05);
            }

            Check(good.IsClientReady, "tcp token handshake accepts valid token");

            sp.Hp = 66;
            gp.Hp = 0;
            for (var i = 0; i < 10; i++)
            {
                System.Threading.Thread.Sleep(5);
                server.Tick(0.05);
                good.Tick(0.05);
            }

            Check(gp.Hp == 66, "tcp token client syncvar");

            var bad = new NetWorld();
            bad.StartClient(new TcpNetTransport { Token = "bad" }, "127.0.0.1", port);
            var bp = new TestPlayer();
            bad.RegisterSceneObject(1, new object[] { bp });
            for (var i = 0; i < 20; i++)
            {
                System.Threading.Thread.Sleep(10);
                server.Tick(0.05);
                bad.Tick(0.05);
            }

            Check(!bad.IsClientReady, "tcp token handshake rejects invalid token");

            server.Stop();
            good.Stop();
            bad.Stop();
        }

        private static void TestKcpTransport()
        {
            var port = GetFreeUdpPort();
            var server = new NetWorld();
            server.StartServer(new KcpNetTransport(), port);
            var sp = new TestPlayer();
            server.RegisterSceneObject(1, new object[] { sp });

            var client = new NetWorld();
            client.StartClient(new KcpNetTransport(), "127.0.0.1", port);
            var cp = new TestPlayer();
            client.RegisterSceneObject(1, new object[] { cp });

            Pump(server, client, 150, 5, () => client.IsClientReady);
            Check(client.IsClientReady, "kcp client ready (handshake + assign)");

            sp.Hp = 77;
            sp.Name = "kcp";
            cp.Hp = 0;
            Pump(server, client, 20, 5, () => cp.Hp == 77);
            Check(cp.Hp == 77 && cp.Name == "kcp", "kcp syncvar");

            client.SendCommand(cp, nameof(TestPlayer.CmdDamage), 7);
            Pump(server, client, 20, 5, () => sp.Commands == 1 && sp.Hp == 70);
            Check(sp.Commands == 1 && sp.Hp == 70, "kcp command");

            server.SendClientRpc(sp, nameof(TestPlayer.RpcNotice), "kcp-rpc-你好");
            Pump(server, client, 20, 5, () => cp.Notices.Count > 0);
            Check(cp.Notices.Count == 1 && cp.Notices[0] == "kcp-rpc-你好", "kcp client rpc unicode");

            // 超过 MTU(470) 的大消息：需要 KCP 分片 / 重组
            var big = new int[6000];
            for (var i = 0; i < big.Length; i++) big[i] = i;
            long expected = 0;
            for (var i = 0; i < big.Length; i++) expected += i;
            client.SendCommand(cp, nameof(TestPlayer.CmdBig), (object)big);
            Pump(server, client, 400, 5, () => sp.BigSum == expected);
            Check(sp.BigSum == expected, "kcp large message fragmentation (>MTU)");

            // 服务器再推一次大消息（下行）验证双向
            var bigDown = new string('x', 3000);
            server.SendClientRpc(sp, nameof(TestPlayer.RpcNotice), bigDown);
            Pump(server, client, 400, 5, () => cp.Notices.Count > 1);
            Check(cp.Notices.Count > 1 && cp.Notices[cp.Notices.Count - 1] == bigDown, "kcp large downstream message");

            server.Stop();
            client.Stop();
        }

        private static void TestKcpTokenValidator()
        {
            var port = GetFreeUdpPort();
            var server = new NetWorld();
            var serverTransport = new KcpNetTransport
            {
                HandshakeTokenValidator = token => token == "ok" ? null : "bad token",
            };
            server.StartServer(serverTransport, port);
            var sp = new TestPlayer();
            server.RegisterSceneObject(1, new object[] { sp });

            var good = new NetWorld();
            good.StartClient(new KcpNetTransport { Token = "ok" }, "127.0.0.1", port);
            var gp = new TestPlayer();
            good.RegisterSceneObject(1, new object[] { gp });
            for (var i = 0; i < 150 && !good.IsClientReady; i++)
            {
                System.Threading.Thread.Sleep(5);
                server.Tick(0.05);
                good.Tick(0.05);
            }

            Check(good.IsClientReady, "kcp token handshake accepts valid token");

            sp.Hp = 55;
            gp.Hp = 0;
            Pump(server, good, 20, 5, () => gp.Hp == 55);
            Check(gp.Hp == 55, "kcp token client syncvar");

            var bad = new NetWorld();
            bad.StartClient(new KcpNetTransport { Token = "bad" }, "127.0.0.1", port);
            var bp = new TestPlayer();
            bad.RegisterSceneObject(1, new object[] { bp });
            for (var i = 0; i < 20; i++)
            {
                System.Threading.Thread.Sleep(5);
                server.Tick(0.05);
                bad.Tick(0.05);
            }

            Check(!bad.IsClientReady, "kcp token handshake rejects invalid token");

            server.Stop();
            good.Stop();
            bad.Stop();
        }
    }
}
