---
name: netsync
description: NetSync 属性驱动的联机同步框架（Unity UPM 包 com.netsync.framework + 纯 .NET Core）：[SyncVar]/[SyncVar(hook=...)]/[Command]/[ClientRpc]/[TargetRpc]/[Server]/[Client]、NetList<T>、NetWorld 的 Local/Host/Server/Client 模式、WebSocket/TCP/KCP 传输（WebSocket 支持 WebGL）、Roslyn 源生成器、握手校验（票据/令牌）。只要项目引用了 com.netsync.framework、asmdef 引用了 NetSync，或代码里出现 NetSync、[SyncVar]、[Command]、[ClientRpc]、[TargetRpc]、NetList<T>、SendCommand/SendClientRpc/SendTargetRpc、NetworkBehaviour/NetworkIdentity/NetSync.NetworkManager，就使用这个 skill——包括安装接入、写同步对象与 RPC、单机/联机共用一套代码、专用服务器与票据握手、服务端复用、排查“客户端没收到/不触发/编译报 NETSYNC001”、性能优化；用户说 NetSync、NetSync 框架、“用 NetSync 写 XX”时也使用。
---

# NetSync

NetSync 是一个 Mirror 风格、但**没有 IL 织入（weaver）**的联机同步框架：用 `[SyncVar]` / `[Command]` / `[ClientRpc]` / `[TargetRpc]` 写游戏逻辑，同一套代码可以跑本地单机（Local）、房主（Host）、纯服务器（Server）和纯客户端（Client）；核心 `Runtime/Core` 不依赖 Unity，可直接复用到 .NET 服务端。细节按第 11 节索引读 `references/`。

## 1. 思维模型（先记住这 6 条）

1. **服务器权威，客户端只消费**。`[SyncVar]` 字段只有服务器能改；服务器每 `SyncIntervalMs`（默认 50ms）比对序列化结果，**有变化才下发**；客户端收到后写回同名字段并触发 hook `(oldValue, newValue)`。客户端改本地字段不会发回服务器，下一次同步会被覆盖。
2. **没有织入，所以 RPC 必须显式发送**。直接写 `CmdHit(10)` 只是普通方法调用，不会发包。必须用基类方法：
   - 客户端 → 服务器：`SendCommand(nameof(CmdX), args...)`
   - 服务器 → 所有客户端：`SendClientRpc(nameof(RpcX), args...)`
   - 服务器 → 指定连接：`SendTargetRpc(connId, nameof(RpcX), args...)`
   - 纯 .NET 没有基类方法时，用 `world.SendCommand(target, nameof(...), args)` / `SendClientRpc` / `SendTargetRpc`。
3. **`[Server]` / `[Client]` 只在 RPC 分发时自动校验**；本地直接调用不会被拦截，需要守卫时用 `InvokeGuarded(nameof(M), args...)` 或自己 `if (!IsServer) return;`。
4. **核心是 `NetWorld`，Unity 层只是外壳**。`NetworkManager`（MonoBehaviour）持有 `NetWorld`，在 `Update` 里调 `World.Tick(Time.unscaledDeltaTime)`；`NetworkBehaviour` / `NetworkIdentity` 是 Unity 适配，纯 .NET 侧用普通类 + `[SyncVar]`/RPC 特性 + 可选 `INetLifecycle`，交给 `world.RegisterSceneObject`。
5. **`partial` 才有零反射快速路径**。使用 NetSync 特性的类写成 `partial`，源生成器会生成序列化/hook/RPC 的直调代码（`INetSyncGenerated`）；不写 `partial` 会报 `NETSYNC001` 并自动回退反射，功能一致但更慢、IL2CPP 下需要保留元数据。
6. **同一对象的所有组件共享 netId**。场景对象两端 `_netId` 必须非 0 且一致；动态对象由服务器 `SpawnDynamic` / `NetworkIdentity.Spawn()` 自动分配。

## 2. 安装 / 接入

### Unity 项目（UPM，已内置编译好的源生成器，无需额外依赖）

`Packages/manifest.json` 的 `dependencies` 里加一条（地址三选一）：

```json
"com.netsync.framework": "https://github.com/flappyzheng/Net-Sync.git"
```

- 本地开发：`"file:../相对路径/NetSync"`（相对 `Packages/` 目录；改了本地代码立即生效，但 UPM 不会提示更新，需手动点刷新/Resolve）
- 锁定版本：`"https://github.com/flappyzheng/Net-Sync.git#v1.0.3"`（或 commit hash）

或把整个 `NetSync` 文件夹拷到 `Packages/com.netsync.framework`（**保留全部 `.meta`**，尤其 `Analyzer/NetSync.SourceGenerator.dll.meta`，它带 `RoslynAnalyzer` 标签）。

自己的 asmdef 加上 `"references": ["NetSync"]`（若引用了 `NetworkBehaviour` 等 Unity 层类型）。要求 Unity 2021.3+ / C# 9；源生成器以 Roslyn 4.3 编译，兼容 Unity 2022.3。

### 纯 .NET 服务端

- `Runtime/Core/` 不依赖 UnityEngine：可直接链接源码，或 `ProjectReference` 包内 `Server~/NetSync.Core.csproj`（netstandard2.1，C# 9）；
- 想让服务端业务类也走源生成器（零反射），再引用 `SourceGenerator~/NetSync.SourceGenerator.csproj`，设 `OutputItemType="Analyzer" ReferenceOutputAssembly="false"`；
- 最小示例见 `references/server.md`。

## 3. 最小可用示例

```csharp
using NetSync;
using UnityEngine;

// partial：源生成器生成零反射实现（不写 partial 也能跑，只是回退反射并报 NETSYNC001）
public sealed partial class PlayerNet : NetworkBehaviour
{
    [SyncVar(hook = nameof(OnHpChanged))]
    public int Hp = 100;

    [SyncVar] public string Name = "player";
    [SyncVar] public readonly NetList<int> Items = new NetList<int>(); // 必须挂 [SyncVar]

    public override void OnStartServer() { /* 仅服务器：初始化权威状态 */ }
    public override void OnStartClient() { /* 仅客户端：搭 UI / 订阅表现 */ }

    private void OnHpChanged(int oldValue, int newValue) { /* 客户端/host 收到新值后触发 */ }

    [Command(requiresAuthority = false)]
    public void CmdHit(int amount, NetConnection? sender = null) // 末尾 NetConnection 参数自动填发送方
    {
        Hp -= amount; // 服务器执行
    }

    [ClientRpc]
    public void RpcNotice(string text) { /* 所有客户端执行 */ }

    [TargetRpc]
    public void TargetSync(NetConnection? target = null) { /* 指定客户端执行 */ }

    private void Update()
    {
        if (!IsClient || !IsClientReady) return;
        // 直接调 CmdHit(10) 不会发包，必须走 SendCommand
        // SendCommand(nameof(CmdHit), 10);
    }
}
```

Unity 场景搭建：

1. 场景里建一个物体挂 `NetSync.NetworkManager`（设置 Port/Address/TransportKind）；
2. 业务物体挂 `NetSync.NetworkIdentity`（场景对象 `_netId` 填非 0，例如 1，两端一致）+ 你的 `NetworkBehaviour`；
3. 在场景加载完成后的入口（如 `Start()` 或大厅流程里）启动：

```csharp
var manager = NetworkManager.Singleton; // 注意工程里若已有同名类，写全 NetSync.NetworkManager
manager.Address = "127.0.0.1";
manager.Port = 28800;
manager.TransportKind = NetTransportKind.WebSocket; // 默认 WebSocket；可切 Tcp / Kcp（Kcp 走 UDP，延迟最低）
manager.StartLocal();   // 纯单机：服务器+本地客户端同实例，不监听端口
manager.StartHost();    // 本地 Host + 监听，可接远端
manager.StartClient();  // 连远端（或 Host）
manager.StartServer();  // headless 专用服务器（无本地客户端）
```

`NetworkManager` 的属性：`Address / Port / MaxConnections / TransportKind / WebSocketPath / PathValidator / Token / TokenValidator / World / Singleton`；实例方法 `StopNetwork()` 停止监听/断开网络（`OnDestroy` 也会自动调用）。生命周期回调：`OnStartServer / OnStartClient / OnStopServer / OnStopClient`。

## 4. 开发流程（推荐顺序，agent 照此推进）

1. **先定权威与模式**：谁算结果（服务器权威）、要跑哪几种模式（`Local` 单机 / `Host` 房主 / `ServerOnly` 专用服 / `ClientOnly` 客机）。同一套 `NetworkBehaviour` 四种模式都能跑，**不要在业务类里写 `if (单机)` 分叉**，用 `IsServer / IsClient / IsHost` 判断即可。
2. **设计同步对象**：一个玩法对象 = 一个 `sealed partial class XxxNet : NetworkBehaviour`。只把客户端画得出画面的状态放 `[SyncVar]`；完整数据/服务器私有状态放普通字段（只在服务器存在）。
3. **写逻辑**：
   - 服务器改 `[SyncVar]` 字段 → 自动同步（客户端收到触发 hook）；
   - 客户端输入 → `[Command]` 改服务器状态（**发送用 `SendCommand`**）；
   - 服务器事件/动画 → `[ClientRpc]`（**`SendClientRpc`**）或 `[TargetRpc]`（**`SendTargetRpc`**）；
   - 需要“全量对齐/重连补发”→ 在 `OnStartClient` 里读 `[SyncVar]` 状态重建表现，或发一个 `[TargetRpc]` 快照。
4. **接入场景**：Unity 场景物体挂 `NetworkIdentity(_netId=1)` + `XxxNet`，`NetworkManager` 按模式 `StartLocal/StartHost/StartServer/StartClient`；动态对象走 prefab + `RegisterPrefab` + `Spawn()`。纯 .NET 侧业务类交给 `NetWorld.RegisterSceneObject`。
5. **先离线验证再进 Unity**：纯 C# 逻辑可以用控制台 + 内存回环 `NetWorld` 测（Local 和 Server+Client 各跑一遍：SyncVar/hook/Command/Rpc/Spawn，模板见 `references/recipes.md` 第 8 节）。Unity 里再验证场景、输入和表现。
6. **收尾检查**：`partial`（无 `NETSYNC001`）→ 字段类型可序列化 → 场景 `_netId` 两端一致 → RPC 都走 `SendXxx` → 稳态 tick 无 GC（不 new 数组/闭包/字符串拼接）。

## 5. 核心规则与常见坑

**特性与序列化**
- `[SyncVar]` 字段支持：基元、`enum`、`string`、一维数组、`List<T>`、`NetList<T>`、实现 `INetSerializable` 的类型、`[Serializable]` 的 class/struct（字段按名称序数排序，Unity 与 .NET 两端顺序一致，最大深度 16）。
- `[SyncVar]` 不能是 `static`/`const`/`readonly`，**唯一例外是 `readonly NetList<T>`**（客户端原地清空/回填，保持引用不变）。
- `NetList<T>` 是**整体下发**（规模小才合适），不是增量协议。
- hook 方法签名：`(T oldValue, T newValue)` 或 `(object oldValue, object newValue)`；名字写错只会在运行时打 warning。
- RPC 只支持非泛型 `void` 方法；参数类型必须可序列化；末尾可选的 `NetConnection` 参数不参与线格式（Command 收到发送方，TargetRpc 收到目标连接）。
- 方法名重载不支持：`SendCommand(nameof(X))` 按名字找第一个匹配的同类 RPC；同一个类里别给 RPC 起重载。
- 两端兼容性：SyncVar 字段按**名称序数**排序；RPC 方法按 `名称 → 参数个数 → 参数类型全名 → Kind` 排序生成 id。两端业务类字段/方法集合必须一致（同一份源码最稳）；源生成器与反射的线格式一致，可混用。

**运行与权限**
- `Command` 的 `requiresAuthority` 默认 `false`；为 `true` 时要求 sender 是对象 Owner（`OwnerConnectionId == 连接 id`，`SpawnDynamic` 的 `ownerConnectionId` 或 `NetworkIdentity.OwnerConnectionId`）。
- Host / Local 的本地连接 id 固定为 `0`（`NetWorld.LocalHostConnectionId`）；纯 Server 无本地客户端时 `LocalConnectionId = -1`。
- `ClientOnly` 客户端刚启动时 `IsClientReady` 为 false，此时发的 Command 会被丢弃——等 `IsClientReady` 再发（通常在 `Update` 里等）。
- 场景对象必须在 `StartXxx` **之前**已经存在于场景里（`NetworkManager.RegisterSceneObjects` 在启动时 `FindObjectsOfType<NetworkIdentity>(true)` 扫描一次）；纯 .NET 里在 `StartXxx` 之后 `RegisterSceneObject` 也可以。
- 动态对象：服务器 `world.SpawnDynamic(prefabKey, behaviours)`（Unity：物体挂 `NetworkIdentity` + `_prefabKey`，`NetworkManager.RegisterPrefab(key, prefab)`，服务器上 `identity.Spawn()`）；客户端由 `PrefabSpawnHandler` 实例化同一 prefab；销毁用 `world.DespawnObject(obj)`。
- 同一个进程只应有一个活跃 `NetWorld`（`NetWorld.Active`）。
- **WebGL 传输限制**：WebGL 只有 `WebSocketNetTransport` 可用（自动走浏览器 WebSocket 桥接 `NetSyncWebSocket.jslib`，仅客户端，可直连原生服务端 / Fantasy Gate；https 页面需 `wss://`，`WebSocketPath` 可直接写完整 wss 地址）；`TcpNetTransport` / `KcpNetTransport`（UDP）在 WebGL 下抛 `NotSupportedException`。
- `WebSocketNetTransport` 只跑明文 `ws://`（RFC 6455，含 7/16/64 位帧长、分片、Ping/Pong/Close，单消息上限 8MB）；`wss://` 由 Nginx/LB 终止 TLS 后转发。`TcpNetTransport` 是 4 字节小端长度前缀（单帧上限 8MB，超限断开）。`KcpNetTransport` 是可靠 UDP（协议/参数对齐 Fantasy：5 字节 `[KcpHeader][ChannelId]` 头 + KCP conv，MTU 470，nodelay 1/5/2/1，窗口 8192/65535，minrto 30ms；自动分片重组，单消息上限 8MB；服务端/客户端端口号相同但走 UDP；握手 500ms 重试；`Token` 在 RequestConnection 里发给服务端）。
- IL2CPP：包内 `Runtime/link.xml` 已保留 `NetSync`；非 partial（反射路径）的业务类所在程序集也要在 `link.xml` 保留，或直接写成 `partial` 用生成代码。

## 6. API 速查

| 位置 | 成员 |
| --- | --- |
| `NetworkBehaviour` | `IsServer / IsClient / IsHost / IsOwner / IsClientReady / NetId / World / Identity`；`SendCommand / SendClientRpc / SendTargetRpc / InvokeGuarded`；`OnStartServer / OnStartClient / OnStopServer / OnStopClient` |
| `NetworkIdentity` | `NetId / PrefabKey / OwnerConnectionId / IsSpawned / Spawn()` |
| `NetworkManager` | `Address / Port / MaxConnections / TransportKind / WebSocketPath / PathValidator / Token / TokenValidator / World / Singleton`；`StartLocal / StartHost / StartServer / StartClient / StopNetwork`；`RegisterPrefab(key, prefab)` |
| `NetWorld` | `IsServer / IsClient / IsHost / IsClientReady / Mode / LocalConnectionId / ServerConnectionCount / SyncIntervalMs / Active`；`StartLocal / StartHost(t,p) / StartServer(t,p) / StartClient(t,h,p) / Stop / Tick(dt)`；`RegisterSceneObject(netId, behaviours) / SpawnDynamic(prefabKey, behaviours, netId=0, owner=-1) / DespawnObject(obj)`；`SendCommand / SendClientRpc / SendTargetRpc / InvokeGuarded` |
| `NetConnection` | `Id / IsLocal / IsReady` |
| `NetWriter` / `NetReader` | `WriteByte/Bool/Short/UShort/Int/UInt/Long/ULong/Float/Double/String/Bytes`，`Reset / ToArray / ToArraySegment`；`ReadXxx / Skip / Position / Remaining` |
| `INetTransport` | `ClientConnected / ClientDisconnected / DataReceived` 事件，`IsServerActive / IsClientActive / IsClientConnected`，`StartServer(port) / StartClient(host, port) / Stop / SendToClient / SendToServer / Poll` |
| `INetLifecycle` | `OnStartServer / OnStartClient / OnStopServer / OnStopClient`（纯 .NET 业务类可选实现） |
| `INetSerializable` | `Serialize(NetWriter) / Deserialize(NetReader)`（完全自定义线格式，优先于反射） |
| 配置 | `NetLog.Warning / Error`（Unity 层自动接到 `Debug.LogWarning/LogError`）；`world.SyncIntervalMs`（默认 50） |

完整说明见 `references/api.md`。

## 7. 源生成器

- 源码在 `SourceGenerator~/`，生成器 DLL 已内嵌在 `Analyzer/NetSync.SourceGenerator.dll`（`RoslynAnalyzer` 标签，所有平台取消勾选）。改源码后：`cd SourceGenerator~ && dotnet build -c Release`，Release 构建会把 DLL 自动复制到 `Analyzer/`（需要 .NET SDK 6+）。
- 对 `partial` 类生成 `INetSyncGenerated` 显式接口实现：`NetWriteSyncVars / NetApplySyncVars / NetInvokeLocalSyncHooks / NetWriteRpcArgs / NetReadRpcArgs / NetInvokeRpc / NetReadAndInvokeRpc`。字段内联读写（基元/`string`/枚举/内联 struct/class/`NetList<T>` 元素），RPC 参数按 id switch，接收端零 `object[]`、零 `MethodInfo.Invoke`。
- 诊断：
  - `NETSYNC001`：使用 NetSync 特性但类没写 `partial` → 回退反射；
  - `NETSYNC002`：生成器内部异常（报 bug 用）；
  - `NETSYNC003`：基类也含 NetSync 成员 → 跳过生成，回退反射。
- 新增/修改 partial 类后等 Unity 编译一次（或重新生成）才会更新生成代码。

## 8. 专用服务器复用与握手校验

- 纯 .NET 服务器：实现 `INetLifecycle` 的普通类（或 MonoBehaviour）挂 `[SyncVar]`/RPC 特性，`world.RegisterSceneObject` 后 `world.Tick(0.05)` 循环驱动。服务端权威逻辑与 Unity 客户端共享同一份类源码。
- Unity headless 战斗服：`NetworkManager.StartServer()`（`ServerOnly` 模式，无本地客户端）；服务器端注意用 `IsServer && !IsClient` 判断“专用服”，此时不要等客户端提交才开打以外的本地默认行为。
- 客户端带票据直连（推荐的大厅分房模式）：
  - WebSocket —— 服务端：`manager.PathValidator = target => target == "/?ticket=ok" ? null : "bad ticket";`（返回非空即回 HTTP 401 并断开，校验在握手阶段完成）；客户端：`manager.WebSocketPath = "/?ticket=" + ticket; manager.StartClient();`（`Path` / `WebSocketPath` 支持查询串）；
  - KCP / TCP —— 服务端：`manager.TokenValidator = token => token == ticket ? null : "bad ticket";`（KCP 回 Disconnect 带原因，TCP 直接断开）；客户端：`manager.Token = ticket;`（`KcpNetTransport.Token` / `TcpNetTransport.Token` 同理）；
  - 票据内容 / 开局数据建议由大厅签发、战斗服本地验签（HMAC），握手通过后再 `RegisterSceneObject` 的业务类即可读到合法对局数据。同一份 `BattleTicketAuth.ValidateToken(string ticket)` 可同时接 `PathValidator`（先 `ExtractTicket`）和 `TokenValidator`。

## 9. 性能

- 稳态零分配：SyncVar 无变化时每行为复用 `ScratchWriter` 序列化比字节，2000 次 server+client tick 分配 0 字节（见验证工程）。
- 变化时才 `CopySegment`/发包；`NetWriter.WriteString` 用 `Encoding.UTF8.GetByteCount` + `GetBytes(..., byte[])` 零分配；接收端 `NetReader` 对 payload 做零拷贝切片；`NetReadAndInvokeRpc` 直接读参调用。
- 纯 Server 且无远端连接时直接跳过同步 tick。
- 已知优化空间：字段变化时的消息 `byte[]` 分配（可接对象池）、赋值置脏标记（当前每 tick 全量序列化比字节，字段多时再考虑）。
- `NetList<T>`/数组/`List<T>` 每次变化整包下发，元素多或改动频繁时注意带宽。

## 10. 验证与排错（先看这里）

- 官方验证工程：`RollsRoyceClient/Tools/NetSyncVerify`（纯 .NET 控制台，`dotnet run -c Release`，覆盖序列化、Local/Server/Client、Spawn、守卫、TCP（含令牌）、WebSocket（含路径校验）、KCP（握手/同步/RPC/>MTU 分片/令牌）、源生成器、零分配）。新特性最好先在类似回环测试里跑通再进 Unity。
- 常见现象 → 排查表、诊断码、IL2CPP/WebGL 注意事项见 `references/troubleshooting.md`。

## 11. references 索引

| 文件 | 内容 |
| --- | --- |
| `references/api.md` | 完整 API：特性、线格式、`NetWorld`/`NetWriter`/`NetReader`、传输层、Unity 层、`INetTransport` 事件时序 |
| `references/unity.md` | Unity 接入细节：manifest/asmdef、场景与 prefab、NetworkManager 生命周期、IL2CPP link.xml、WebGL、握手票据示例 |
| `references/server.md` | 纯 .NET 服务端复用：`NetSync.Core.csproj`、csproj 片段、最小服务器、源码共享、专用服/大厅分房 |
| `references/recipes.md` | 常见玩法写法：单机/联机共用、动态 Spawn、断线重连与快照、输入 Command、自定义传输（含 Fantasy 房间通道/WebGL） |
| `references/troubleshooting.md` | 排错清单、诊断码 `NETSYNC001~003`、性能注意事项、测试验证 |
