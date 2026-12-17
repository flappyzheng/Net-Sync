# Unity 接入与使用

要求 Unity 2021.3+（C# 9）。包内已包含编译好的源生成器 `Analyzer/NetSync.SourceGenerator.dll`（Roslyn 4.3，兼容 Unity 2022.3），不需要额外安装依赖。

## 1. 安装

`Packages/manifest.json` 的 `dependencies` 加一条：

```json
"com.netsync.framework": "file:../相对路径/NetSync"
```

- 本地路径相对 `Packages/` 目录（例如工作区里 `RollsRoyceClient/RollsRoyce/Packages` → `file:../../../NetSync`）；
- 分发/复用换成 `"https://github.com/flappyzheng/Net-Sync.git"`（可跟 `#v1.0.3` 或 commit）；
- 或直接拷到 `Packages/com.netsync.framework`（**保留 `.meta`，尤其 `Analyzer/NetSync.SourceGenerator.dll.meta`**）。

**git 来源更新注意**：UPM 会把首次解析到的 commit 写进 `Packages/packages-lock.json`（`hash`）并缓存到 `Library/PackageCache`，仓库远端有新提交时**不会自动拉取**。要更新到最新版：
1. 在 Package Manager 里点该包的 Update（或移除后重新 Add）；
2. 或删掉 `packages-lock.json` 里 `com.netsync.framework` 那一段 + 删除 `Library/PackageCache/com.netsync.framework*`，再重新打开工程 Resolve；
3. 或在 URL 后锁定到新 tag/commit（如 `#v1.0.3`）强制变更解析结果。

**Local 包的「更新」注意**：UPM 对 `file:` 本地包不会显示 Update 提示，改了 `package.json`/源码后在 Package Manager 点刷新（或在 Unity 里触发 Resolve Packages）才会刷新版本号；git 来源的包才会按 commit 显示 Update。

自己的 asmdef 加引用：

```json
{ "references": ["NetSync"] }
```

脚本里 `using NetSync;`。若工程里已有别的 `NetworkManager`（例如 Colyseus），写全 `NetSync.NetworkManager`，避免 CS0104。

## 2. 场景搭建

1. 建一个空物体挂 `NetSync.NetworkManager`（场景里只需要一个）；
2. 业务物体挂 `NetSync.NetworkIdentity` + 你的 `NetworkBehaviour`；
   - 场景对象：`_netId` 填非 0 且**服务端与客户端场景一致**（例如 `BattleHost` 填 1）；
   - 同一个物体上的多个 `NetworkBehaviour` 共享该 netId；
3. 在**场景加载完成之后**（例如 `Start()` 或大厅流程里）启动：

```csharp
var manager = GetComponent<NetSync.NetworkManager>(); // 或 NetworkManager.Singleton
manager.Address = "127.0.0.1";
manager.Port = 28800;
manager.TransportKind = NetTransportKind.WebSocket; // 默认；可切 Tcp / Kcp
manager.StartLocal();   // 单机：服务器 + 本地客户端同实例，不占端口
// manager.StartHost();   // 房主：本地 Host + 监听，可接远端
// manager.StartClient(); // 客户端：连 Address:Port
// manager.StartServer(); // 专用服：只监听，无本地客户端
```

`NetworkManager.RegisterSceneObjects()` 在启动时扫描当前场景里的所有 `NetworkIdentity`（含 inactive），所以 **`StartXxx` 之前场景对象必须已存在**。

停止：`manager.StopNetwork()`（实例方法）会 `World.Stop()` 并清空状态；如果宿主物体也销毁，直接 `Destroy(manager.gameObject)` 会走 `OnDestroy → StopNetwork()`。

### 生命周期顺序

- Server：`StartServer/StartHost` → 场景对象 `OnStartServer` → 每个客户端连接时分配 connectionId（0 是 Host 本地）并发送全量状态 → 之后每 50ms 检查 `[SyncVar]` 变更。
- Client：`StartClient` → 等握手 → 收到服务器 `AssignConnection` 后 `IsClientReady = true` → 场景对象 `OnStartClient`（此时 `[SyncVar]`/`NetList` 已是服务器下发的初始值，可在 `OnStartClient` 里做一次 `ApplySnapshot()` 式重建）。
- 客户端 `Update` 里发 Command 前记得判 `IsClient && IsClientReady`，否则早期 Command 会被丢弃。
- Host / Local：`IsServer` 与 `IsClient` 同时为 true，`IsClientReady` 恒为 true，本地连接 id 为 0。

## 3. 动态生成对象（prefab）

```csharp
// 1) 注册 prefab（key 与 prefab 上 NetworkIdentity._prefabKey 一致）
NetworkManager.RegisterPrefab("bullet", bulletPrefab);

// 2) prefab 根挂 NetworkIdentity（_prefabKey = "bullet"）+ 业务 NetworkBehaviour
// 3) 服务器生成：
var player = world.SpawnDynamic("bullet", new object[] { bulletNet }, ownerConnectionId: connId);
//   Unity 组件上等价于 identity.Spawn()（netId 自动分配）
// 4) 客户端由 NetworkManager 的 PrefabSpawnHandler 自动 Instantiate 并交给 NetWorld
// 5) 销毁：
world.DespawnObject(obj); // 客户端 PrefabDespawnHandler 自动 Destroy
```

`ownerConnectionId` 用于 `requiresAuthority = true` 的 Command 校验（`IsOwner`）。

## 4. 传输与平台

- 默认 `NetTransportKind.WebSocket`（`WebSocketNetTransport`）：RFC 6455、`ws://`，适合走 Nginx / LB 反代；`wss://` 由网关终止 TLS。
- `TcpNetTransport`：4 字节小端长度前缀，内网/本机直连；单帧上限 8MB；可选 `Token` / `TokenValidator` 握手令牌。
- `KcpNetTransport`：可靠 UDP，延迟最低，适合实时对战；参数对齐 Fantasy（MTU 470、nodelay 1/5/2/1、窗口 8192/65535、minrto 30ms），大消息自动分片；可选 `Token` / `TokenValidator` 握手令牌；同一端口号走 UDP，两端需同时切换。
- 三者都是**主线程 `Poll()`**（`NetworkManager.Update` 里驱动），无后台线程，事件在 Unity 主线程派发，可以直接操作 GameObject / UI。
- **WebGL**：`WebSocketNetTransport` 自动使用浏览器 WebSocket 桥接（`Runtime/Plugins/WebGL/NetSyncWebSocket.jslib`，仅客户端），可直连原生 WebSocket 服务端 / Fantasy Gate；`ws://` 仅在 http 页面可用，https 页面必须 `wss://`（`manager.WebSocketPath = "wss://host/ws?ticket=..."`）。`TcpNetTransport` / `KcpNetTransport` 在 WebGL 下抛 `NotSupportedException`（不能开裸 Socket / UDP）。
- **IL2CPP**：包内 `Runtime/link.xml` 已保留 `NetSync` 程序集。业务类都写成 `partial`（生成代码直调字段/RPC）最稳；非 partial 走反射的类所在程序集要在自己的 `link.xml` 保留（如 `<assembly fullname="Your.Game" preserve="all" />`）。

## 5. 握手校验（专用服 + 票据直连）

服务端在握手阶段拦下无票/假票连接（WebSocket 用 `PathValidator`；KCP / TCP 用 `TokenValidator`）：

```csharp
// 专用服（ServerOnly）
manager.PathValidator = target =>
{
    // target 形如 "/?ticket=b2.xxx"，返回 null 放行，返回原因字符串回 HTTP 401 并断开
    var ticket = ExtractQuery(target, "ticket");
    return ValidateTicket(ticket) ? null : "invalid ticket";
};
manager.TokenValidator = token =>
{
    // KCP 在 RequestConnection 里、TCP 在首帧里带来 token；返回 null 放行，非空则拒绝（KCP 回 Disconnect 带原因，TCP 断开）
    return ValidateTicket(token) ? null : "invalid ticket";
};
manager.StartServer();
```

客户端带票直连：

```csharp
manager.Address = host;
manager.Port = port;
manager.TransportKind = Transport; // WebSocket / Tcp / Kcp，两端一致
manager.WebSocketPath = "/?ticket=" + ticket; // WebSocket：查询串直接拼在路径上；ticket 只用 base64url/点号时无需转义
manager.Token = ticket;                       // Tcp / Kcp：握手令牌
manager.StartClient();
```

推荐流程（大厅分房）：

1. 大厅 1001 给自己的战斗服分配一个已注册的 room（ip:port），用 HMAC 签发包含 `roomId|openId|battleId|seed|gameMode|subMode|lineups` 的票据；
2. 客户端 `StartClient` 带 `?ticket=` 直连战斗服；
3. 战斗服 `PathValidator` / `TokenValidator` 本地验签（与大厅共用 `RR_AUTH_SECRET` / `auth.local.json`），通过后把开局数据写进业务静态上下文（例如 `BattleMatchContext`），首个合法票据绑定对局；验签失败回 401 / Disconnect，客户端 `IsClientReady` 永远为 false；
4. 战斗服结算由服务端上报大厅（不要信任客户端上报），大厅按 `battleId` 幂等结算。

## 6. 与单机共用一套代码

同一套 `partial class XxxNet : NetworkBehaviour`：

| 模式 | 启动 | 行为 |
| --- | --- | --- |
| 单机 PVE | `StartLocal()` | `IsServer=true, IsClient=true`，无端口、无网络包；本地 hook 也会触发 |
| 房主联机 | `StartHost()` | 本地模拟 + 接远端；RPC 在本地直接执行，同步发给远端 |
| 专用服 | `StartServer()` | 只跑 `IsServer` 逻辑；`IsClient=false`，无本地表现触发 |
| 客机 | `StartClient()` | 只跑 `IsClient` 逻辑（`OnStartClient`/hook/`[ClientRpc]`），`IsServer=false` |

业务类里用 `IsServer` / `IsClient` / `IsHost` / `IsOwner` 分支，不要按“有没有网络”分叉代码。
