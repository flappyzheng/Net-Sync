# NetSync API 参考

命名空间 `NetSync`。核心（`Runtime/Core`）不依赖 Unity；Unity 层（`Runtime/Unity`）只是薄封装。

## 1. 特性

| 特性 | 位置 | 说明 |
| --- | --- | --- |
| `[SyncVar]` | 字段 | 服务器权威值，按同步间隔检查变更并下发 |
| `[SyncVar(hook = nameof(OnChanged))]` / `[SyncVar(nameof(OnChanged))]` | 字段 | 值变化后回调（Host/Local 本地直接触发；客户端收到后触发） |
| `[Command]` / `[Command(requiresAuthority = true)]` | 方法 | 客户端 → 服务器；默认不校验 Owner，`requiresAuthority = true` 时要求 sender 是对象 Owner |
| `[ClientRpc]` | 方法 | 服务器 → 所有客户端（Host 会同时在本地执行） |
| `[TargetRpc]` | 方法 | 服务器 → 指定连接（`SendTargetRpc(connectionId, ...)`） |
| `[Server]` | 方法/类 | RPC 分发时校验必须在服务器端执行 |
| `[Client]` | 方法/类 | RPC 分发时校验必须在客户端执行 |

### SyncVar 规则

- 类型必须可被 `NetSerializer` 序列化：基元、`enum`、`string`、`char`、一维数组、`List<T>`、`NetList<T>`、`INetSerializable`、`[Serializable]` 的 class/struct（递归字段按名称序数排序，最大深度 16）。
- 不能是 `static` / `const` / `readonly`；**`readonly NetList<T>` 是唯一允许的 readonly 字段**（客户端原地清空/回填，引用不变）。
- 字段顺序统一按**字段名序数**排序（源生成器与反射一致），两端字段集合要一致。
- 客户端写本地 `[SyncVar]` 字段不会同步回服务器；下次服务器下发时被覆盖。
- `[SyncVar]` 在同一次同步里序列化为连续字节；`NetList<T>`、数组、`List<T>` 是**整值下发**（变化才发，没有增量协议）。
- hook 签名：`void M(T oldValue, T newValue)` 或 `void M(object oldValue, object newValue)`；找不到只在运行时打 warning。
- 服务器/host 在 `SyncState` 每 tick 对每个对象序列化到复用缓冲比较字节；没有变化不下发、不分配。

### RPC 规则

- 仅支持非泛型 `void` 方法；同一类里不要给 RPC 方法重载（按名字查找，只认第一个）。
- 参数类型必须可序列化（同 SyncVar 规则）；末尾可选的 `NetConnection` 参数不进入线格式：
  - `[Command]`：收到发起命令的连接（sender）；
  - `[TargetRpc]`：收到目标连接。
- 方法按 `名称（序数）→ 参数个数 → 参数类型全名 → Kind` 排序生成方法 id，两端一致即可互换。
- 发送入口：
  - `NetworkBehaviour`：`SendCommand(nameof(X), args...)`、`SendClientRpc(nameof(X), args...)`、`SendTargetRpc(connId, nameof(X), args...)`；
  - `NetWorld`：`world.SendCommand(target, nameof(X), args...)`、`world.SendClientRpc(target, ...)`、`world.SendTargetRpc(connectionId, target, ...)`。
- 行为细节：
  - `SendCommand` 在服务器/Host 上直接本地调用服务器方法（不发包）；Client 端未就绪（`!IsClientReady`）时丢弃并 warning。
  - `SendClientRpc` 在 Host 上先本地执行再广播远端；无远端连接时只本地执行。
  - `SendTargetRpc` 目标连接为本地连接（Host 的 0）时本地执行。
  - `[Server]` / `[Client]` 在 RPC 分发时校验，不满足直接丢弃；本地直接调用不受保护，用 `InvokeGuarded(nameof(M), args...)` 返回是否执行。
  - `requiresAuthority=true` 的 Command 要求 `sender.Id == obj.OwnerConnectionId`（静态场景对象默认 `-1`，没人满足，所以要么 `requiresAuthority=false`，要么 spawn 时传 `ownerConnectionId`）。

## 2. 线格式与序列化

- 多字节数值一律**小端**；`float`/`double` 为 IEEE 754 位模式。
- `string`：`int32` UTF-8 字节数 + UTF-8 内容（`null` → 长度 `-1`）。
- 数组 / `List<T>` / `NetList<T>`：先读元素个数（`null` → `-1`）再逐元素序列化。
- `[Serializable]` 类型：按字段名序数排序，逐字段递归（最大深度 16）。
- `INetSerializable`：`void Serialize(NetWriter w)` / `void Deserialize(NetReader r)`，优先于反射。
- `WriteBytes(byte[])` 带长度前缀（null → -1）；`WriteBytes(ArraySegment)` 也带长度前缀；`WriteBytes(buffer, offset, count)` 是裸写（不带长度，收端需自己知道长度）。

`NetWriter`：`WriteByte/WriteBool/WriteSByte/WriteShort/WriteUShort/WriteInt/WriteUInt/WriteLong/WriteULong/WriteFloat/WriteDouble/WriteString/WriteBytes(byte[]|ArraySegment|buffer,offset,count)`，`Reset()`（保留容量）、`Length`、`ToArray()`、`ToArraySegment()`（零拷贝切片，复用缓冲时注意只在下次写入前有效）。

`NetReader`：`NetReader(byte[] buffer)` 或 `NetReader(byte[] buffer, int offset, int count)`（零拷贝切片）；`ReadByte/ReadBool/ReadSByte/ReadShort/ReadUShort/ReadInt/ReadUInt/ReadLong/ReadULong/ReadFloat/ReadDouble/ReadString/ReadBytes/ReadRawBytes(count)`，`Skip(n)`、`Position`、`Remaining`。

## 3. NetWorld（核心状态机）

```csharp
var world = new NetWorld();
world.StartLocal();                       // Host 模式，无传输层：服务器 + 本地客户端同实例（单机）
world.StartHost(transport, port);         // 本地 Host + 监听远端
world.StartServer(transport, port);       // 专用服务器（无本地客户端）
world.StartClient(transport, host, port); // 纯客户端

while (running) { world.Tick(0.05); }     // 收包(Poll) + 每 50ms 同步检查
```

| 成员 | 说明 |
| --- | --- |
| `Active` | 当前进程唯一的活跃 `NetWorld` |
| `IsServer / IsClient / IsHost / Mode / IsClientReady` | 运行态。`IsClientReady`：Host/Local 为 true；Client 需收到服务器 `AssignConnection` 且传输层已连上；Server 恒 false |
| `LocalConnectionId` | Host/Local = 0；Server/Client 运行时 = -1 |
| `ServerConnectionCount` / `RemoteConnections` | 服务端连接数（Host 含本地连接 0）/ 远端连接枚举 |
| `SyncIntervalMs` | 同步间隔，默认 50ms（20Hz） |
| `RegisterSceneObject(netId, behaviours)` | 注册场景对象；服务端立即 Spawn，客户端等待服务器 Spawn 消息后激活。`netId` 不能为 0 |
| `SpawnDynamic(prefabKey, behaviours, netId = 0, ownerConnectionId = -1)` | 服务端动态 Spawn；`netId=0` 自动分配（从 100000 起）；返回 `NetObject` |
| `DespawnObject(obj)` | 服务端销毁并通知客户端 |
| `SendCommand / SendClientRpc / SendTargetRpc / InvokeGuarded` | 非 Unity 业务类用的 RPC 入口 |
| `PrefabSpawnHandler` / `PrefabDespawnHandler` | 客户端动态对象生命周期回调（Unity `NetworkManager` 会设置） |
| `Objects` | `IReadOnlyDictionary<uint, NetObject>` |

`NetConnection`：`Id`（服务端连接 id；客户端固定 0）、`IsLocal`、`IsReady`。

`NetObject`：`NetId`、`PrefabKey`、`OwnerConnectionId`、`IsSpawned`、`IsSceneObject`、`IsDynamic`、`Behaviours`。

## 4. 传输层

```csharp
public interface INetTransport
{
    event Action<int>? ClientConnected;              // 服务端：握手完成；客户端：连接完成（connId=0）
    event Action<int>? ClientDisconnected;           // 断开（含握手/校验被拒）
    event Action<int, byte[]>? DataReceived;         // 完整消息帧（服务端 connId 为来源连接；客户端为 0）
    bool IsServerActive { get; }
    bool IsClientActive { get; }
    bool IsClientConnected { get; }
    void StartServer(int port);
    void StartClient(string host, int port);
    void Stop();
    void SendToClient(int connectionId, byte[] payload);
    void SendToServer(byte[] payload);
    void Poll();                                     // 主线程驱动，事件都在 Poll 内派发
}
```

| 实现 | 说明 |
| --- | --- |
| `WebSocketNetTransport`（默认） | RFC 6455 握手 + 二进制帧，客户端/服务端同一实现；`Path` 握手路径（可带 `?ticket=...`）；服务端 `HandshakePathValidator`（`Func<string,string?>`：请求目标 → `null` 放行 / 非空拒绝原因，回 HTTP 401 并断开）；支持 7/16/64 位帧长、分片、Ping/Pong/Close，单消息上限 8MB；只跑 `ws://`，`wss://` 由 LB/Nginx 终止；**WebGL 下切到浏览器 WebSocket 桥接（仅客户端，`Runtime/Plugins/WebGL/NetSyncWebSocket.jslib`）**，`Path` 可直接写完整 `wss://` 地址 |
| `TcpNetTransport` | 4 字节小端长度前缀 + payload，裸 TCP；单帧上限 8MB（超限断开）；可选 `Token`（客户端首帧）与 `HandshakeTokenValidator`（服务端首帧校验，返回非空即断开）；WebGL 下抛 `NotSupportedException` |
| `KcpNetTransport` | 可靠 UDP（KCP，协议/参数对齐 Fantasy）：UDP 包 = `[1B KcpHeader][4B ChannelId LE][payload]`，握手 RequestConnection → WaitConfirmConnection → ConfirmConnection → ConfirmConnection（冲突回 RepeatChannelId，断开回 Disconnect）；MTU 470、nodelay(1,5,2,1)、sndwnd 8192 / rcvwnd 65535、minrto 30ms；大消息自动分片重组，单消息上限 8MB；可选 `Token`（随 RequestConnection 发送）与 `HandshakeTokenValidator`（返回非空回 Disconnect 带原因）；WebGL 下抛 `NotSupportedException` |
| 自定义 | 实现 `INetTransport` 即可（Fantasy 房间通道等） |

可选能力（自定义传输层按需实现）：
- `IClientConnectionCloser.DisconnectClient(connId)`：`NetWorld.DisconnectConnection` 靠它真正断开底层连接；不实现时只会从 NetWorld 里移除，底层连接仍然挂着；
- `IClientBroadcaster.SendToClients(connIds, payload)`：广播一次交给传输层，适合需要把帧再装进自己协议消息的实现。

事件/数据约定：
- 一个 `DataReceived` 的 `byte[]` 就是一条完整 NetSync 消息（传输层负责拆包/粘包）；
- `SendToClient` / `SendToServer` 接收完整消息，负责分包发送；
- 服务端 `connId` 由传输层分配且唯一，断开时 `ClientDisconnected(connId)`；客户端所有事件 `connId = 0`。
- Host 模式的传输层只作为服务器监听（`Server` + 本地连接 0 在 NetWorld 内直接处理，不走网络）。

## 5. Unity 层

- `NetSync.NetworkManager`（`MonoBehaviour`，`[DisallowMultipleComponent]`）：`Port / Address / MaxConnections / TransportKind / WebSocketPath / PathValidator / Token / TokenValidator`；`StartLocal() / StartHost() / StartServer() / StartClient() / StopNetwork()`；`World`；静态 `Singleton`；静态 `RegisterPrefab(key, prefab)`；`Update` 驱动 `World.Tick(Time.unscaledDeltaTime)`。`Awake` 设置 `NetLog` 输出到 `Debug.LogWarning/LogError`。`CreateTransport` 按 `TransportKind` 创建对应传输并注入 `PathValidator`（WebSocket）或 `Token` / `TokenValidator`（Tcp / Kcp）。
- `NetSync.NetworkIdentity`（`MonoBehaviour`）：`[SerializeField] _netId`、`_prefabKey`；`NetId / PrefabKey / OwnerConnectionId / IsSpawned`；`Spawn()`（仅服务器，动态对象）。
- `NetSync.NetworkBehaviour`（`MonoBehaviour`，实现 `INetLifecycle`）：`IsServer / IsClient / IsHost / IsOwner / IsClientReady / NetId / Identity / World`；virtual `OnStartServer/OnStartClient/OnStopServer/OnStopClient`；protected `SendCommand / SendClientRpc / SendTargetRpc / InvokeGuarded`。

> 工程里若已有同名 `NetworkManager`（如 Colyseus 的），请写全 `NetSync.NetworkManager`，避免 CS0104。

## 6. 其他

- `INetLifecycle`：`OnStartServer / OnStartClient / OnStopServer / OnStopClient`——纯 .NET 业务类可选实现；Unity 侧由 `NetworkBehaviour` 提供 virtual 方法。
- `NetLog.Warning(string)` / `NetLog.Error(string)`：默认写 `Console.WriteLine`；Unity 层在 `NetworkManager.Awake` 接到 `Debug.LogWarning/LogError`。
- `NetTransportKind`：`Tcp = 0`，`WebSocket = 1`，`Kcp = 2`。
- `NetWorldMode`：`None / Server / Client / Host`（`Local` 即 Host + 本地连接）。
