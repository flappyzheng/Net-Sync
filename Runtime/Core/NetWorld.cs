#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace NetSync
{
    /// <summary>
    /// 属性驱动的联机世界（服务端 / 客户端 / Host 单机三合一）。
    ///
    /// 开发方式：
    /// - 字段标 [SyncVar]：服务器改值 → 50ms 内自动比对差异下发 → 客户端写回字段并触发 hook；
    /// - 方法标 [Command] / [ClientRpc] / [TargetRpc]：用 SendCommand / SendClientRpc / SendTargetRpc 发起；
    /// - 方法标 [Server] / [Client]：分发时校验执行端；直接调用请配合 IsServer / IsClient 判断；
    /// - Host / Local 模式：单机直接跑同一套对象，Command 本地直调、ClientRpc 本地直执行、SyncVar hook 本地触发，
    ///   不需要改业务代码即可从单机切到联机。
    ///
    /// 纯 C#，无 Unity 依赖；Unity 侧由 NetworkManager / NetworkIdentity / NetworkBehaviour 薄封装。
    /// </summary>
    public sealed class NetWorld
    {
        public const int LocalHostConnectionId = 0;

        /// <summary>Unity 侧当前运行中的世界（多世界并行测试请直接持有实例）。</summary>
        public static NetWorld? Active { get; private set; }

        private const byte MsgAssignConnection = 1;
        private const byte MsgSpawn = 2;
        private const byte MsgDespawn = 3;
        private const byte MsgSyncState = 4;
        private const byte MsgCommand = 5;
        private const byte MsgClientRpc = 6;
        private const byte MsgTargetRpc = 7;

        private readonly Dictionary<uint, NetObject> _objects = new Dictionary<uint, NetObject>();
        private readonly Dictionary<object, Binding> _bindings = new Dictionary<object, Binding>(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<int, NetConnection> _connections = new Dictionary<int, NetConnection>();
        private readonly List<int> _broadcastTargets = new List<int>();
        private readonly List<uint> _orderedIds = new List<uint>();
        private readonly NetWriter _packetWriter = new NetWriter(256);

        private INetTransport? _transport;
        private NetConnection? _localConnection;
        private double _syncAccumulatorMs;
        private uint _nextDynamicNetId = 100000;
        private bool _assigned;

        /// <summary>服务端是否处于运行态（含 Host）。</summary>
        public bool IsServer => Mode == NetWorldMode.Server || Mode == NetWorldMode.Host;

        /// <summary>客户端是否处于运行态（含 Host 的本地客户端）。</summary>
        public bool IsClient => Mode == NetWorldMode.Client || Mode == NetWorldMode.Host;

        public bool IsHost => Mode == NetWorldMode.Host;

        public NetWorldMode Mode { get; private set; }

        public int LocalConnectionId { get; private set; } = -1;

        /// <summary>客户端连接就绪（已连上传输层并收到服务器分配的连接 id）。</summary>
        public bool IsClientReady
        {
            get
            {
                if (!IsClient) return false;
                if (IsHost) return true;
                return _assigned && _transport != null && _transport.IsClientConnected;
            }
        }

        /// <summary>服务端对象实例变化事件：连接建立（含 Host 本地连接 0）。connId 为连接 id。</summary>
        public event Action<int>? ClientConnected;

        /// <summary>服务端对象实例变化事件：连接断开（含 DisconnectConnection 踢人）。</summary>
        public event Action<int>? ClientDisconnected;

        /// <summary>客户端 transport 断开事件（供重连逻辑冻结本地状态）。</summary>
        public event Action? OnClientDisconnected;

        /// <summary>服务端视角的连接快照枚举（Host 含本地连接 0）。</summary>
        public IEnumerable<NetConnection> Connections => _connections.Values;

        /// <summary>服务端主动断开指定连接（Host 本地连接 0 不可断开）。会触发 ClientDisconnected。</summary>
        public void DisconnectConnection(int connectionId)
        {
            if (!IsServer) return;
            if (!_connections.TryGetValue(connectionId, out var conn)) return;
            if (conn.IsLocal) return;
            _connections.Remove(connectionId);
            if (_transport is IClientConnectionCloser closer)
            {
                try
                {
                    closer.DisconnectClient(connectionId);
                }
                catch (Exception e)
                {
                    NetLog.Warning("transport disconnect failed: " + e.Message);
                }
            }

            ClientDisconnected?.Invoke(connectionId);
        }

        /// <summary>服务端视角的连接数（Host 含本地连接 0，与 Mirror 的 NetworkServer.connections.Count 口径一致）。</summary>
        public int ServerConnectionCount => _connections.Count;

        /// <summary>远端连接（不含 Host 本地连接）。</summary>
        public IEnumerable<NetConnection> RemoteConnections
        {
            get
            {
                foreach (var kv in _connections)
                {
                    if (!kv.Value.IsLocal) yield return kv.Value;
                }
            }
        }

        /// <summary>同步检查间隔（毫秒），默认 50ms（20Hz）。</summary>
        public double SyncIntervalMs { get; set; } = 50.0;

        /// <summary>客户端收到服务器 Spawn（动态对象）时的预制体创建回调：返回对象上的组件列表。</summary>
        public Func<uint, string, object[]?>? PrefabSpawnHandler;

        /// <summary>客户端收到 Despawn 时销毁动态对象的回调。</summary>
        public Action<uint>? PrefabDespawnHandler;

        public IReadOnlyDictionary<uint, NetObject> Objects => _objects;

        // ---------------- 生命周期 ----------------

        /// <summary>单机模式：服务器 + 本地客户端同进程，无传输层。最接近「像单机一样开发」。</summary>
        public void StartLocal()
        {
            if (Mode != NetWorldMode.None) Stop();
            Mode = NetWorldMode.Host;
            LocalConnectionId = LocalHostConnectionId;
            _localConnection = new NetConnection { Id = LocalHostConnectionId, IsLocal = true, IsReady = true };
            _connections[_localConnection.Id] = _localConnection;
            _assigned = true;
            Active = this;
            ClientConnected?.Invoke(_localConnection.Id);
        }

        /// <summary>Host 模式：本地做服务器和客户端，同时可接受远端客户端接入。</summary>
        public void StartHost(INetTransport transport, int port)
        {
            if (Mode != NetWorldMode.None) Stop();
            Mode = NetWorldMode.Host;
            LocalConnectionId = LocalHostConnectionId;
            _localConnection = new NetConnection { Id = LocalHostConnectionId, IsLocal = true, IsReady = true };
            _connections[_localConnection.Id] = _localConnection;
            _assigned = true;
            Active = this;
            AttachServerTransport(transport, port);
            ClientConnected?.Invoke(_localConnection.Id);
        }

        /// <summary>专用服务器模式（headless）。</summary>
        public void StartServer(INetTransport transport, int port)
        {
            if (Mode != NetWorldMode.None) Stop();
            Mode = NetWorldMode.Server;
            LocalConnectionId = -1;
            Active = this;
            AttachServerTransport(transport, port);
        }

        /// <summary>纯客户端模式。</summary>
        public void StartClient(INetTransport transport, string host, int port)
        {
            if (Mode != NetWorldMode.None) Stop();
            Mode = NetWorldMode.Client;
            LocalConnectionId = -1;
            _assigned = false;
            Active = this;
            _transport = transport;
            transport.ClientConnected += OnTransportClientConnected;
            transport.ClientDisconnected += OnTransportClientDisconnected;
            transport.DataReceived += OnTransportDataReceived;
            transport.StartClient(host, port);
        }

        public void Stop()
        {
            if (Mode == NetWorldMode.None) return;

            // 通知生命周期
            foreach (var kv in _objects)
            {
                var obj = kv.Value;
                if (!obj.IsSpawned) continue;
                for (var i = obj.Behaviours.Count - 1; i >= 0; i--)
                {
                    if (IsClient) SafeStopLifecycle(obj.Behaviours[i].Target, false);
                    if (IsServer) SafeStopLifecycle(obj.Behaviours[i].Target, true);
                }

                obj.IsSpawned = false;
            }

            if (_transport != null)
            {
                _transport.ClientConnected -= OnTransportClientConnected;
                _transport.ClientDisconnected -= OnTransportClientDisconnected;
                _transport.DataReceived -= OnTransportDataReceived;
                try
                {
                    _transport.Stop();
                }
                catch (Exception e)
                {
                    NetLog.Warning("transport stop failed: " + e.Message);
                }
            }

            _transport = null;
            _localConnection = null;
            _connections.Clear();
            _objects.Clear();
            _bindings.Clear();
            _orderedIds.Clear();
            _assigned = false;
            LocalConnectionId = -1;
            _syncAccumulatorMs = 0;
            Mode = NetWorldMode.None;
            if (ReferenceEquals(Active, this)) Active = null;
        }

        private void AttachServerTransport(INetTransport transport, int port)
        {
            _transport = transport;
            transport.ClientConnected += OnTransportClientConnected;
            transport.ClientDisconnected += OnTransportClientDisconnected;
            transport.DataReceived += OnTransportDataReceived;
            transport.StartServer(port);
        }

        private void OnTransportClientConnected(int connectionId)
        {
            if (!IsServer) return;
            var conn = new NetConnection { Id = connectionId, IsLocal = false };
            _connections[connectionId] = conn;

            // 先分配连接 id（客户端据此判断 ready，并用于 [Command] 的 sender / Owner 校验）
            var assign = new NetWriter(8);
            assign.WriteByte(MsgAssignConnection);
            assign.WriteInt(connectionId);
            SendToConnection(conn, assign.ToArray());

            SendFullStateTo(conn);
            conn.IsReady = true;
            ClientConnected?.Invoke(connectionId);
        }

        private void OnTransportClientDisconnected(int connectionId)
        {
            if (IsServer)
            {
                if (_connections.TryGetValue(connectionId, out var conn))
                {
                    _connections.Remove(connectionId);
                    if (!conn.IsLocal) ClientDisconnected?.Invoke(connectionId);
                }

                return;
            }

            if (IsClient)
            {
                OnClientDisconnected?.Invoke();
            }
        }

        private void OnTransportDataReceived(int connectionId, byte[] data)
        {
            if (data == null || data.Length == 0) return;

            if (IsServer && !IsClient) // Server：只收客户端上行
            {
                HandleClientToServer(connectionId, data);
            }
            else if (!IsServer && IsClient) // Client：只收服务器下行
            {
                HandleServerToClient(data);
            }
            else if (IsServer && IsClient)
            {
                // Host 的传输层是服务器侧监听，不会收到客户端下行
                HandleClientToServer(connectionId, data);
            }
        }

        // ---------------- 对象注册 / Spawn ----------------

        /// <summary>注册场景对象。服务端立即 Spawn；客户端等待服务器 Spawn 消息后激活。</summary>
        public NetObject RegisterSceneObject(uint netId, IReadOnlyList<object> behaviours)
        {
            if (netId == 0)
            {
                NetLog.Warning("场景对象 netId 不能为 0（两端需显式填写同一 netId）");
                var zeroObj = RegisterInternal(netId, string.Empty, true, behaviours);
                if (IsServer) SpawnObject(zeroObj, true);
                return zeroObj;
            }

            if (_objects.TryGetValue(netId, out var existing))
            {
                AddMissingBehaviours(existing, behaviours);
                return existing;
            }

            var obj = RegisterInternal(netId, string.Empty, true, behaviours);
            if (IsServer)
            {
                SpawnObject(obj, true);
            }

            return obj;
        }

        /// <summary>服务端动态创建并生成一个网络对象（netId 传 0 自动分配）。</summary>
        public NetObject SpawnDynamic(string prefabKey, IReadOnlyList<object> behaviours, uint netId = 0, int ownerConnectionId = -1)
        {
            if (!IsServer)
            {
                NetLog.Warning("SpawnDynamic 只能在服务器 / Host 调用");
                return null!;
            }

            if (netId == 0) netId = _nextDynamicNetId++;
            var obj = RegisterInternal(netId, prefabKey, false, behaviours);
            obj.IsDynamic = true;
            obj.OwnerConnectionId = ownerConnectionId;
            SpawnObject(obj, true);
            return obj;
        }

        private NetObject RegisterInternal(uint netId, string prefabKey, bool sceneObject, IReadOnlyList<object> behaviours)
        {
            var obj = new NetObject(netId, prefabKey, sceneObject);
            if (behaviours != null)
            {
                for (var i = 0; i < behaviours.Count; i++)
                {
                    if (behaviours[i] == null) continue;
                    AttachBehaviour(obj, behaviours[i]);
                }
            }

            _objects[netId] = obj;
            _orderedIds.Add(netId);
            return obj;
        }

        private void AddMissingBehaviours(NetObject obj, IReadOnlyList<object> behaviours)
        {
            if (behaviours == null) return;
            for (var i = 0; i < behaviours.Count; i++)
            {
                var target = behaviours[i];
                if (target == null || _bindings.ContainsKey(target)) continue;
                AttachBehaviour(obj, target);
            }
        }

        private void AttachBehaviour(NetObject obj, object target)
        {
            var index = obj.Behaviours.Count;
            var state = obj.AddBehaviour(target);
            _bindings[target] = new Binding(obj, index);
            if (IsServer && obj.IsSpawned)
            {
                // 补挂的组件：补发状态
                CaptureBaseline(state);
                if (IsHost && state.Generated == null) CaptureHookValues(state);
                if (_connections.Count > 0)
                {
                    Broadcast(BuildSyncState(obj, index, state.LastSentBytes!));
                }
            }
        }

        private void SpawnObject(NetObject obj, bool broadcastSpawn)
        {
            if (obj.IsSpawned) return;
            obj.IsSpawned = true;

            for (var i = 0; i < obj.Behaviours.Count; i++)
            {
                var beh = obj.Behaviours[i];
                SafeLifecycle(beh.Target, true);
                if (IsHost) SafeLifecycle(beh.Target, false);
                CaptureBaseline(beh);
                if (IsHost && beh.Generated == null) CaptureHookValues(beh);
            }

            if (!broadcastSpawn || _connections.Count == 0) return;

            var spawnMessage = BuildSpawn(obj);
            Broadcast(spawnMessage);
            for (var i = 0; i < obj.Behaviours.Count; i++)
            {
                var beh = obj.Behaviours[i];
                if (beh.LastSentBytes == null) CaptureBaseline(beh);
                Broadcast(BuildSyncState(obj, i, beh.LastSentBytes!));
            }
        }

        private void CaptureBaseline(NetBehaviourState beh)
        {
            SerializeSyncFields(beh);
            beh.LastSentBytes = CopySegment(beh.ScratchWriter.ToArraySegment(), beh.LastSentBytes);
            beh.HasSentState = true;
        }

        private void SendFullStateTo(NetConnection conn)
        {
            // 按注册顺序发送，保证客户端对象引用可用
            for (var i = 0; i < _orderedIds.Count; i++)
            {
                if (!_objects.TryGetValue(_orderedIds[i], out var obj) || !obj.IsSpawned) continue;
                SendToConnection(conn, BuildSpawn(obj));
                for (var b = 0; b < obj.Behaviours.Count; b++)
                {
                    var beh = obj.Behaviours[b];
                    // 必须序列化当前字段值：服务端空闲多局（0 连接）期间 SyncVar 变化不会进入 FlushSyncVars，
                    // 直接沿用 LastSentBytes 会把上一局残留状态（如 BattleOver=true）发给新连接。
                    CaptureBaseline(beh);
                    SendToConnection(conn, BuildSyncState(obj, b, beh.LastSentBytes!));
                }
            }
        }

        /// <summary>服务器销毁对象。</summary>
        public void DespawnObject(NetObject obj)
        {
            if (obj == null || !IsServer) return;
            obj.IsSpawned = false;
            for (var i = 0; i < obj.Behaviours.Count; i++)
            {
                var beh = obj.Behaviours[i];
                SafeStopLifecycle(beh.Target, true);
                if (IsHost) SafeStopLifecycle(beh.Target, false);
                _bindings.Remove(beh.Target);
            }

            _objects.Remove(obj.NetId);
            _orderedIds.Remove(obj.NetId);

            if (_connections.Count > 0)
            {
                _packetWriter.Reset();
                _packetWriter.WriteByte(MsgDespawn);
                _packetWriter.WriteUInt(obj.NetId);
                Broadcast(_packetWriter.ToArray());
            }
        }

        // ---------------- Tick / 同步 ----------------

        public void Tick(double deltaSeconds)
        {
            _transport?.Poll();

            if (!IsServer) return;
            var deltaMs = deltaSeconds * 1000.0;
            if (deltaMs < 0) deltaMs = 0;
            _syncAccumulatorMs += deltaMs;
            if (_syncAccumulatorMs < SyncIntervalMs) return;
            _syncAccumulatorMs = 0;
            FlushSyncVars();
        }

        private void FlushSyncVars()
        {
            // 纯 Server 且没有任何远端连接：没人收，不必每 tick 序列化比对
            if (!IsClient && _connections.Count == 0) return;

            for (var idIndex = 0; idIndex < _orderedIds.Count; idIndex++)
            {
                if (!_objects.TryGetValue(_orderedIds[idIndex], out var obj) || !obj.IsSpawned) continue;
                for (var b = 0; b < obj.Behaviours.Count; b++)
                {
                    var beh = obj.Behaviours[b];
                    SerializeSyncFields(beh);
                    var seg = beh.ScratchWriter.ToArraySegment();
                    if (beh.HasSentState && SegmentEquals(seg, beh.LastSentBytes)) continue;

                    // Host/Local 生成代码的本地 hook 需要上一份状态：先另存旧字节（复用缓冲）
                    if (IsClient && beh.Generated != null && beh.LastSentBytes != null)
                    {
                        beh.HookOldBytes = CopySegment(new ArraySegment<byte>(beh.LastSentBytes), beh.HookOldBytes);
                    }

                    beh.LastSentBytes = CopySegment(seg, beh.LastSentBytes);
                    beh.HasSentState = true;

                    // Host / Local：本地客户端与服务器同实例，直接触发 hook 作为「本地同步完成」
                    if (IsClient) InvokeLocalHooks(beh, beh.HookOldBytes);

                    if (_connections.Count == 1 && IsHost) continue; // 只有本地连接，无需发网络包
                    Broadcast(BuildSyncState(obj, b, seg));
                }
            }
        }

        /// <summary>把 SyncVar 序列化到 beh.ScratchWriter（不分配），返回字节数。</summary>
        private static int SerializeSyncFields(NetBehaviourState beh)
        {
            var writer = beh.ScratchWriter;
            writer.Reset();
            if (beh.Generated != null)
            {
                beh.Generated.NetWriteSyncVars(writer);
                return writer.Length;
            }

            var fields = beh.Meta.SyncFields;
            for (var i = 0; i < fields.Length; i++)
            {
                var field = fields[i].Field;
                NetSerializer.Write(writer, field.GetValue(beh.Target), field.FieldType);
            }

            return writer.Length;
        }

        private static byte[] CopySegment(ArraySegment<byte> segment, byte[]? reuse)
        {
            var target = reuse != null && reuse.Length == segment.Count ? reuse : new byte[segment.Count];
            if (segment.Count > 0) Buffer.BlockCopy(segment.Array!, segment.Offset, target, 0, segment.Count);
            return target;
        }

        private static bool SegmentEquals(ArraySegment<byte> segment, byte[]? bytes)
        {
            if (bytes == null || bytes.Length != segment.Count) return false;
            var buffer = segment.Array!;
            var offset = segment.Offset;
            for (var i = 0; i < segment.Count; i++)
            {
                if (buffer[offset + i] != bytes[i]) return false;
            }

            return true;
        }

        private void InvokeLocalHooks(NetBehaviourState beh, byte[]? previousBytes)
        {
            if (beh.Generated != null)
            {
                if (previousBytes == null) return;
                try
                {
                    beh.Generated.NetInvokeLocalSyncHooks(new NetReader(previousBytes));
                }
                catch (Exception e)
                {
                    NetLog.Error($"SyncVar hook（生成代码）异常 {beh.Target.GetType().Name}: {e.InnerException ?? e}");
                }

                return;
            }

            var fields = beh.Meta.SyncFields;
            if (fields.Length == 0) return;
            if (beh.HookValues == null || beh.HookValues.Length != fields.Length)
            {
                CaptureHookValues(beh);
                return;
            }

            for (var i = 0; i < fields.Length; i++)
            {
                var fm = fields[i];
                var newValue = fm.Field.GetValue(beh.Target);
                var oldValue = beh.HookValues[i];
                if (ValuesEqual(oldValue, newValue, fm.Field.FieldType)) continue;
                InvokeHook(beh.Target, fm, oldValue, newValue);
                beh.HookValues[i] = CloneForHook(newValue, fm.Field.FieldType);
            }
        }

        private void CaptureHookValues(NetBehaviourState beh)
        {
            var fields = beh.Meta.SyncFields;
            var values = new object?[fields.Length];
            for (var i = 0; i < fields.Length; i++)
            {
                values[i] = CloneForHook(fields[i].Field.GetValue(beh.Target), fields[i].Field.FieldType);
            }

            beh.HookValues = values;
        }

        private static object? CloneForHook(object? value, Type type)
        {
            if (value == null) return null;
            if (value is string || type.IsPrimitive || type.IsEnum) return value;
            if (value is IList list)
            {
                var copy = (IList)Activator.CreateInstance(type)!;
                for (var i = 0; i < list.Count; i++) copy.Add(list[i]);
                return copy;
            }

            // 结构体按值拷贝
            if (type.IsValueType) return value;
            return value;
        }

        private static bool ValuesEqual(object? a, object? b, Type type)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (a is IList la && b is IList lb)
            {
                if (la.Count != lb.Count) return false;
                for (var i = 0; i < la.Count; i++)
                {
                    if (!Equals(la[i], lb[i])) return false;
                }

                return true;
            }

            if (type.IsValueType || type == typeof(string)) return Equals(a, b);
            return NetSerializer.BytesEqual(a, b, type);
        }

        private static void InvokeHook(object target, SyncFieldMeta fm, object? oldValue, object? newValue)
        {
            if (fm.Hook == null) return;
            try
            {
                fm.Hook.Invoke(target, new[] { oldValue, newValue });
            }
            catch (Exception e)
            {
                NetLog.Error($"SyncVar hook 异常 {target.GetType().Name}.{fm.Field.Name}: {e.InnerException ?? e}");
            }
        }

        // ---------------- RPC：发送方 API ----------------

        public void SendCommand(object target, string methodName, params object?[] args)
        {
            if (!TryResolve(target, out var obj, out var behaviourIndex, out var beh)) return;
            var meta = beh.Meta.FindMethod(methodName, RpcKind.Command);
            if (meta == null)
            {
                NetLog.Error($"找不到 [Command] 方法: {target.GetType().Name}.{methodName}");
                return;
            }

            if (IsServer)
            {
                InvokeOnServer(obj, beh, meta, args, _localConnection ?? new NetConnection { Id = LocalConnectionId, IsLocal = true });
                return;
            }

            if (!IsClient || _transport == null) return;
            if (!IsClientReady)
            {
                NetLog.Warning($"[Command] 连接未就绪，已丢弃: {target.GetType().Name}.{methodName}");
                return;
            }

            var data = BuildRpcMessage(MsgCommand, obj, behaviourIndex, beh, meta, args);
            _transport.SendToServer(data);
        }

        public void SendClientRpc(object target, string methodName, params object?[] args)
        {
            if (!IsServer)
            {
                NetLog.Warning($"[ClientRpc] 只能在服务器 / Host 调用: {methodName}");
                return;
            }

            if (!TryResolve(target, out var obj, out var behaviourIndex, out var beh)) return;
            var meta = beh.Meta.FindMethod(methodName, RpcKind.ClientRpc);
            if (meta == null)
            {
                NetLog.Error($"找不到 [ClientRpc] 方法: {target.GetType().Name}.{methodName}");
                return;
            }

            if (IsHost)
            {
                InvokeOnClient(beh, meta, args, null);
            }

            if (_connections.Count == 0) return;
            var data = BuildRpcMessage(MsgClientRpc, obj, behaviourIndex, beh, meta, args);
            Broadcast(data);
        }

        public void SendTargetRpc(int connectionId, object target, string methodName, params object?[] args)
        {
            if (!IsServer)
            {
                NetLog.Warning($"[TargetRpc] 只能在服务器 / Host 调用: {methodName}");
                return;
            }

            if (!TryResolve(target, out var obj, out var behaviourIndex, out var beh)) return;
            var meta = beh.Meta.FindMethod(methodName, RpcKind.TargetRpc);
            if (meta == null)
            {
                NetLog.Error($"找不到 [TargetRpc] 方法: {target.GetType().Name}.{methodName}");
                return;
            }

            if (!_connections.TryGetValue(connectionId, out var conn))
            {
                NetLog.Warning($"[TargetRpc] 目标连接不存在 conn={connectionId}: {methodName}");
                return;
            }

            if (conn.IsLocal)
            {
                InvokeOnClient(beh, meta, args, null);
                return;
            }

            var data = BuildRpcMessage(MsgTargetRpc, obj, behaviourIndex, beh, meta, args);
            SendToConnection(conn, data);
        }

        /// <summary>
        /// 带 [Server]/[Client] 守卫的显式调用入口：不经网络，只在本地且所在端合法时执行。
        /// 直接调用普通方法不会被运行时拦截，需要守卫时请用这个方法。
        /// </summary>
        public bool InvokeGuarded(object target, string methodName, params object?[] args)
        {
            var type = target.GetType();
            MethodInfo? method = null;
            var methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (var i = 0; i < methods.Length; i++)
            {
                if (methods[i].Name == methodName)
                {
                    method = methods[i];
                    break;
                }
            }

            if (method == null)
            {
                NetLog.Error($"InvokeGuarded 找不到方法: {type.Name}.{methodName}");
                return false;
            }

            var requireServer = method.GetCustomAttribute<ServerAttribute>() != null || type.GetCustomAttribute<ServerAttribute>() != null;
            var requireClient = method.GetCustomAttribute<ClientAttribute>() != null || type.GetCustomAttribute<ClientAttribute>() != null;
            if (requireServer && !IsServer)
            {
                NetLog.Warning($"方法 {type.Name}.{methodName} 标了 [Server]，当前不是服务器端，已跳过");
                return false;
            }

            if (requireClient && !IsClient)
            {
                NetLog.Warning($"方法 {type.Name}.{methodName} 标了 [Client]，当前不是客户端，已跳过");
                return false;
            }

            try
            {
                method.Invoke(target, args);
                return true;
            }
            catch (Exception e)
            {
                NetLog.Error($"InvokeGuarded 异常 {type.Name}.{methodName}: {e.InnerException ?? e}");
                return false;
            }
        }

        // ---------------- 收到消息后的分发 ----------------

        private void HandleClientToServer(int connectionId, byte[] data)
        {
            if (!_connections.TryGetValue(connectionId, out var conn))
            {
                conn = new NetConnection { Id = connectionId, IsReady = true };
                _connections[connectionId] = conn;
            }

            var reader = new NetReader(data);
            var type = reader.ReadByte();
            if (type != MsgCommand)
            {
                NetLog.Warning($"服务器收到未知上行消息类型 {type}");
                return;
            }

            var netId = reader.ReadUInt();
            var behaviourIndex = reader.ReadByte();
            var methodId = reader.ReadUShort();
            if (!_objects.TryGetValue(netId, out var obj) || behaviourIndex >= obj.Behaviours.Count)
            {
                NetLog.Warning($"[Command] 对象或组件不存在 netId={netId} behaviour={behaviourIndex}");
                return;
            }

            var beh = obj.Behaviours[behaviourIndex];
            var meta = FindRpcById(beh.Meta, methodId, RpcKind.Command);
            if (meta == null)
            {
                NetLog.Warning($"[Command] 方法 id 不存在 id={methodId}");
                return;
            }

            InvokeOnServerFromReader(obj, beh, meta, reader, conn);
        }

        private void HandleServerToClient(byte[] data)
        {
            var reader = new NetReader(data);
            var type = reader.ReadByte();
            switch (type)
            {
                case MsgAssignConnection:
                    LocalConnectionId = reader.ReadInt();
                    _assigned = true;
                    break;

                case MsgSpawn:
                {
                    var netId = reader.ReadUInt();
                    var prefabKey = reader.ReadString() ?? string.Empty;
                    var owner = reader.ReadInt();
                    HandleSpawn(netId, prefabKey, owner);
                    break;
                }

                case MsgDespawn:
                {
                    var netId = reader.ReadUInt();
                    HandleDespawn(netId);
                    break;
                }

                case MsgSyncState:
                {
                    var netId = reader.ReadUInt();
                    var behaviourIndex = reader.ReadByte();
                    var payloadLength = reader.ReadInt();
                    ApplySyncState(netId, behaviourIndex, new NetReader(reader.RawBuffer, reader.Position, payloadLength));
                    reader.Skip(payloadLength);
                    break;
                }

                case MsgClientRpc:
                case MsgTargetRpc:
                {
                    var netId = reader.ReadUInt();
                    var behaviourIndex = reader.ReadByte();
                    var methodId = reader.ReadUShort();
                    if (!_objects.TryGetValue(netId, out var obj) || behaviourIndex >= obj.Behaviours.Count)
                    {
                        NetLog.Warning($"[ClientRpc] 对象或组件不存在 netId={netId} behaviour={behaviourIndex}");
                        return;
                    }

                    var beh = obj.Behaviours[behaviourIndex];
                    var meta = FindRpcById(beh.Meta, methodId, type == MsgTargetRpc ? RpcKind.TargetRpc : RpcKind.ClientRpc);
                    if (meta == null)
                    {
                        NetLog.Warning($"[ClientRpc] 方法 id 不存在 id={methodId}");
                        return;
                    }

                    InvokeOnClientFromReader(beh, meta, reader, null);
                    break;
                }
            }
        }

        private void HandleSpawn(uint netId, string prefabKey, int ownerConnectionId)
        {
            if (!_objects.TryGetValue(netId, out var obj))
            {
                var created = PrefabSpawnHandler?.Invoke(netId, prefabKey);
                if (created != null)
                {
                    obj = RegisterInternal(netId, prefabKey, false, created);
                    obj.IsDynamic = true;
                }
                else if (!string.IsNullOrEmpty(prefabKey))
                {
                    NetLog.Warning($"客户端找不到预制体且未注册 SpawnHandler netId={netId} prefab={prefabKey}");
                    // 仍建占位对象，保证后续 SyncState 不丢（若有组件列表可挂）
                    obj = RegisterInternal(netId, prefabKey, false, Array.Empty<object>());
                    obj.IsDynamic = true;
                }
                else
                {
                    NetLog.Warning($"客户端找不到场景对象 netId={netId}");
                    obj = RegisterInternal(netId, prefabKey, true, Array.Empty<object>());
                }
            }

            obj.OwnerConnectionId = ownerConnectionId;
            if (obj.IsSpawned) return;
            obj.IsSpawned = true;
            for (var i = 0; i < obj.Behaviours.Count; i++)
            {
                SafeLifecycle(obj.Behaviours[i].Target, false);
            }
        }

        private void HandleDespawn(uint netId)
        {
            if (!_objects.TryGetValue(netId, out var obj)) return;
            for (var i = 0; i < obj.Behaviours.Count; i++)
            {
                SafeStopLifecycle(obj.Behaviours[i].Target, false);
                _bindings.Remove(obj.Behaviours[i].Target);
            }

            var wasDynamic = obj.IsDynamic;
            obj.IsSpawned = false;
            _objects.Remove(netId);
            _orderedIds.Remove(netId);
            if (wasDynamic) PrefabDespawnHandler?.Invoke(netId);
        }

        private void ApplySyncState(uint netId, int behaviourIndex, NetReader reader)
        {
            if (!_objects.TryGetValue(netId, out var obj) || behaviourIndex >= obj.Behaviours.Count) return;
            var beh = obj.Behaviours[behaviourIndex];
            if (beh.Generated != null)
            {
                try
                {
                    beh.Generated.NetApplySyncVars(reader);
                }
                catch (Exception e)
                {
                    NetLog.Error($"SyncVar 应用（生成代码）异常 {beh.Target.GetType().Name}: {e.InnerException ?? e}");
                }

                return;
            }

            var fields = beh.Meta.SyncFields;
            for (var i = 0; i < fields.Length; i++)
            {
                var fm = fields[i];
                var oldValue = fm.Field.GetValue(beh.Target);
                var newValue = NetSerializer.Read(reader, fm.Field.FieldType);
                if (fm.IsNetList)
                {
                    // 只读 NetList 字段：原地清空回填，保持引用不变
                    var existing = oldValue as IList;
                    var incoming = newValue as IList;
                    if (existing != null && incoming != null)
                    {
                        var oldCopy = CloneList(existing, fm.Field.FieldType);
                        existing.Clear();
                        for (var k = 0; k < incoming.Count; k++) existing.Add(incoming[k]);
                        newValue = existing;
                        oldValue = oldCopy;
                    }
                }
                else
                {
                    fm.Field.SetValue(beh.Target, newValue);
                }

                if (!ValuesEqual(oldValue, newValue, fm.Field.FieldType))
                {
                    InvokeHook(beh.Target, fm, oldValue, newValue);
                }
            }
        }

        private static IList CloneList(IList source, Type type)
        {
            var copy = (IList)Activator.CreateInstance(type)!;
            for (var i = 0; i < source.Count; i++) copy.Add(source[i]);
            return copy;
        }

        private static RpcMethodMeta? FindRpcById(NetMeta meta, int id, RpcKind kind)
        {
            if (id < 0 || id >= meta.RpcMethods.Length) return null;
            var method = meta.RpcMethods[id];
            return method.Kind == kind ? method : null;
        }

        private bool CheckServerInvoke(NetObject obj, RpcMethodMeta meta, NetConnection sender)
        {
            if (meta.ClientGuard)
            {
                NetLog.Warning($"[Server] 方法 {meta.Method.Name} 标了 [Client]，拒绝服务器调用");
                return false;
            }

            if (meta.RequiresAuthority && obj.OwnerConnectionId != sender.Id)
            {
                NetLog.Warning($"[Command] {meta.Method.Name} 需要 Owner 权限 conn={sender.Id} owner={obj.OwnerConnectionId}");
                return false;
            }

            return true;
        }

        private void InvokeOnServer(NetObject obj, NetBehaviourState beh, RpcMethodMeta meta, object?[] args, NetConnection sender)
        {
            if (!CheckServerInvoke(obj, meta, sender)) return;
            if (beh.Generated != null) InvokeGenerated(beh, meta, args, sender);
            else InvokeMethod(beh.Target, meta, args, sender);
        }

        private void InvokeOnServerFromReader(NetObject obj, NetBehaviourState beh, RpcMethodMeta meta, NetReader reader, NetConnection sender)
        {
            if (!CheckServerInvoke(obj, meta, sender)) return;
            if (beh.Generated != null)
            {
                try
                {
                    beh.Generated.NetReadAndInvokeRpc(reader, meta.Id, sender);
                }
                catch (Exception e)
                {
                    NetLog.Error($"RPC 执行异常 {beh.Target.GetType().Name}.{meta.Method.Name}: {e.InnerException ?? e}");
                }

                return;
            }

            InvokeMethod(beh.Target, meta, ReadRpcArgs(reader, beh, meta), sender);
        }

        private void InvokeOnClient(NetBehaviourState beh, RpcMethodMeta meta, object?[] args, NetConnection? sender)
        {
            if (meta.ServerGuard)
            {
                NetLog.Warning($"[Client] 方法 {meta.Method.Name} 标了 [Server]，拒绝客户端调用");
                return;
            }

            if (beh.Generated != null) InvokeGenerated(beh, meta, args, sender);
            else InvokeMethod(beh.Target, meta, args, sender);
        }

        private void InvokeOnClientFromReader(NetBehaviourState beh, RpcMethodMeta meta, NetReader reader, NetConnection? sender)
        {
            if (meta.ServerGuard)
            {
                NetLog.Warning($"[Client] 方法 {meta.Method.Name} 标了 [Server]，拒绝客户端调用");
                return;
            }

            if (beh.Generated != null)
            {
                try
                {
                    beh.Generated.NetReadAndInvokeRpc(reader, meta.Id, sender);
                }
                catch (Exception e)
                {
                    NetLog.Error($"RPC 执行异常 {beh.Target.GetType().Name}.{meta.Method.Name}: {e.InnerException ?? e}");
                }

                return;
            }

            InvokeMethod(beh.Target, meta, ReadRpcArgs(reader, beh, meta), sender);
        }

        private static void InvokeGenerated(NetBehaviourState beh, RpcMethodMeta meta, object?[] args, NetConnection? sender)
        {
            if (args == null) args = Array.Empty<object?>();
            if (args.Length != meta.Params.Length)
            {
                NetLog.Error($"RPC {beh.Target.GetType().Name}.{meta.Method.Name} 参数个数不匹配: 期望 {meta.Params.Length} 实际 {args.Length}");
                return;
            }

            try
            {
                beh.Generated!.NetInvokeRpc(meta.Id, args, sender);
            }
            catch (Exception e)
            {
                NetLog.Error($"RPC 执行异常 {beh.Target.GetType().Name}.{meta.Method.Name}: {e.InnerException ?? e}");
            }
        }

        private static void InvokeMethod(object target, RpcMethodMeta meta, object?[] args, NetConnection? sender)
        {
            var wireCount = meta.Params.Length;
            if (args == null) args = Array.Empty<object?>();
            if (args.Length != wireCount)
            {
                NetLog.Error($"RPC {target.GetType().Name}.{meta.Method.Name} 参数个数不匹配: 期望 {wireCount} 实际 {args.Length}");
                return;
            }

            var invokeArgs = meta.HasConnectionParam ? new object?[wireCount + 1] : new object?[wireCount];
            for (var i = 0; i < wireCount; i++) invokeArgs[i] = args[i];
            if (meta.HasConnectionParam) invokeArgs[wireCount] = sender;

            try
            {
                meta.Method.Invoke(target, invokeArgs);
            }
            catch (Exception e)
            {
                NetLog.Error($"RPC 执行异常 {target.GetType().Name}.{meta.Method.Name}: {e.InnerException ?? e}");
            }
        }

        // ---------------- 消息编码 ----------------

        private byte[] BuildSpawn(NetObject obj)
        {
            var w = _packetWriter;
            w.Reset();
            w.WriteByte(MsgSpawn);
            w.WriteUInt(obj.NetId);
            w.WriteString(obj.PrefabKey);
            w.WriteInt(obj.OwnerConnectionId);
            return w.ToArray();
        }

        private byte[] BuildSyncState(NetObject obj, int behaviourIndex, byte[] statePayload)
        {
            return BuildSyncState(obj, behaviourIndex, new ArraySegment<byte>(statePayload));
        }

        private byte[] BuildSyncState(NetObject obj, int behaviourIndex, ArraySegment<byte> statePayload)
        {
            var w = _packetWriter;
            w.Reset();
            w.WriteByte(MsgSyncState);
            w.WriteUInt(obj.NetId);
            w.WriteByte((byte)behaviourIndex);
            w.WriteInt(statePayload.Count);
            w.WriteBytes(statePayload.Array!, statePayload.Offset, statePayload.Count);
            return w.ToArray();
        }

        private byte[] BuildRpcMessage(byte msgType, NetObject obj, int behaviourIndex, NetBehaviourState beh, RpcMethodMeta meta, object?[] args)
        {
            var w = _packetWriter;
            w.Reset();
            w.WriteByte(msgType);
            w.WriteUInt(obj.NetId);
            w.WriteByte((byte)behaviourIndex);
            w.WriteUShort((ushort)meta.Id);

            var wireCount = meta.Params.Length;
            if (args == null) args = Array.Empty<object?>();
            if (args.Length != wireCount)
            {
                throw new ArgumentException($"RPC {meta.Method.Name} 需要 {wireCount} 个参数，实际 {args.Length}");
            }

            if (beh.Generated != null)
            {
                beh.Generated.NetWriteRpcArgs(w, meta.Id, args);
                return w.ToArray();
            }

            for (var i = 0; i < wireCount; i++)
            {
                NetSerializer.Write(w, args[i], meta.Params[i].Type);
            }

            return w.ToArray();
        }

        private static object?[] ReadRpcArgs(NetReader reader, NetBehaviourState beh, RpcMethodMeta meta)
        {
            if (beh.Generated != null)
            {
                return beh.Generated.NetReadRpcArgs(reader, meta.Id);
            }

            var args = new object?[meta.Params.Length];
            for (var i = 0; i < args.Length; i++)
            {
                args[i] = NetSerializer.Read(reader, meta.Params[i].Type);
            }

            return args;
        }

        // ---------------- 传输发送 ----------------

        private void Broadcast(byte[] payload)
        {
            if (_transport is IClientBroadcaster broadcaster)
            {
                _broadcastTargets.Clear();
                foreach (var kv in _connections)
                {
                    if (!kv.Value.IsLocal) _broadcastTargets.Add(kv.Key);
                }

                if (_broadcastTargets.Count > 0) broadcaster.SendToClients(_broadcastTargets, payload);
                return;
            }

            foreach (var kv in _connections)
            {
                var conn = kv.Value;
                if (conn.IsLocal) continue;
                _transport?.SendToClient(conn.Id, payload);
            }
        }

        private void SendToConnection(NetConnection conn, byte[] payload)
        {
            if (conn.IsLocal) return;
            _transport?.SendToClient(conn.Id, payload);
        }

        // ---------------- 工具 ----------------

        private bool TryResolve(object target, out NetObject obj, out int behaviourIndex, out NetBehaviourState beh)
        {
            if (target != null && _bindings.TryGetValue(target, out var binding))
            {
                obj = binding.Object;
                behaviourIndex = binding.Index;
                beh = obj.Behaviours[behaviourIndex];
                return true;
            }

            NetLog.Error($"目标对象未注册到 NetWorld: {(target == null ? "null" : target.GetType().Name)}");
            obj = null!;
            behaviourIndex = -1;
            beh = null!;
            return false;
        }

        private static void SafeLifecycle(object target, bool server)
        {
            if (target is not INetLifecycle lifecycle) return;
            try
            {
                if (server) lifecycle.OnStartServer();
                else lifecycle.OnStartClient();
            }
            catch (Exception e)
            {
                NetLog.Error($"生命周期回调异常 {target.GetType().Name}: {e}");
            }
        }

        private static void SafeStopLifecycle(object target, bool server)
        {
            if (target is not INetLifecycle lifecycle) return;
            try
            {
                if (server) lifecycle.OnStopServer();
                else lifecycle.OnStopClient();
            }
            catch (Exception e)
            {
                NetLog.Error($"生命周期回调异常 {target.GetType().Name}: {e}");
            }
        }

        private static bool ByteArraysEqual(byte[]? a, byte[]? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (var i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }

            return true;
        }

        private readonly struct Binding
        {
            public readonly NetObject Object;
            public readonly int Index;

            public Binding(NetObject obj, int index)
            {
                Object = obj;
                Index = index;
            }
        }

        private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();

            public new bool Equals(object? x, object? y)
            {
                return ReferenceEquals(x, y);
            }

            public int GetHashCode(object obj)
            {
                return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
            }
        }
    }
}
