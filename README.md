# NetSync

属性驱动的通用联机同步框架（Unity 即插即用，纯 C# 核心可复用到 .NET 服务端）。

Mirror 风格开发体验：

- `[SyncVar]` / `[SyncVar(hook = nameof(...))]`：服务器改值，50ms 内自动比对差异下发，客户端写回并触发 hook；
- `[Command]`：客户端 → 服务器；
- `[ClientRpc]`：服务器 → 所有客户端；
- `[TargetRpc]`：服务器 → 指定客户端；
- `[Server]` / `[Client]`：执行端校验；
- `NetList<T>`：替代 `SyncList<T>`；
- `NetworkBehaviour` / `NetworkIdentity` / `NetworkManager`：场景对象 + 动态 Spawn/Despawn；
- 四种运行模式：`Local`（纯单机，无端口）/ `Host` / `ClientOnly` / `ServerOnly`（headless 专用服）；
- 内置传输：`WebSocketNetTransport`（RFC 6455，默认；含 WebGL 浏览器桥接）、`TcpNetTransport`（含握手令牌）、`KcpNetTransport`（可靠 UDP，借鉴 Fantasy 的 KCP 协议与参数），可实现 `INetTransport` 接任意传输；
- Roslyn 源生成器：partial 类零反射快速路径（字段读写/hook/RPC 参数编解码/调用直接生成），非 partial 自动回退反射；
- 稳态零分配：同步无变化 tick 不产生 GC（2000 次 server+client tick 分配 0 字节，见 `NetSyncVerify`）。

## 安装（即插即用）

要求 Unity 2021.3+（C# 9）。包内已包含编译好的源生成器 `Analyzer/NetSync.SourceGenerator.dll`（`RoslynAnalyzer` 标签），**无需额外安装依赖**。

> **使用 AI 助手开发？** 可以把 `Plugins~/netsync/README.md` 里的一句话发给任意 Agent（Claude Code / Codex / Cursor / Copilot 等）自动安装 NetSync skill，随后直接用自然语言让它接入、开发、排错。

### 方式一：直接拷进工程（最简单）

把整个 `NetSync` 文件夹复制为 `<你的 Unity 工程>/Packages/com.netsync.framework`（保留 `.meta` 文件，尤其是 `Analyzer/NetSync.SourceGenerator.dll.meta`）。Unity 打开工程自动加载。

> 也可以放到 `Assets/NetSync`（同样保留 `.meta`），但推荐放 `Packages/` 避免污染业务目录。

### 方式二：manifest 本地路径引用

```json
{
  "dependencies": {
    "com.netsync.framework": "file:../NetSync"
  }
}
```

### 方式三：git / UPM

在 Unity Package Manager 选择 `Add package from git URL`，填：

```
https://github.com/flappyzheng/Net-Sync.git
```

或在 `manifest.json` 写：

```json
{
  "dependencies": {
    "com.netsync.framework": "https://github.com/flappyzheng/Net-Sync.git"
  }
}
```

### 服务端复用（纯 .NET）

`Runtime/Core/` 不依赖 UnityEngine，可把该目录源码链接进 .NET 服务端工程，用同一套业务类 + `NetWorld.StartServer(...)` 驱动；`Runtime/Unity/` 只在 Unity 客户端使用。详见 `Server~/README.md`，其中 `Server~/NetSync.Core.csproj`（netstandard2.1）已配好 Core 源码链接，可直接 `ProjectReference` 或借鉴其 `Compile Include`。

## 快速开始

```csharp
using UnityEngine;
using NetSync;

// partial：源生成器会生成零反射快速路径（不写 partial 也能跑，只是回退反射）
public sealed partial class PlayerNet : NetworkBehaviour
{
    [SyncVar(hook = nameof(OnHpChanged))]
    public int Hp = 100;

    [SyncVar] public string Name = "player";
    [SyncVar] public readonly NetList<int> Items = new NetList<int>();

    public override void OnStartServer() { }
    public override void OnStartClient() { }

    private void OnHpChanged(int oldValue, int newValue) { }

    [Command(requiresAuthority = false)]
    public void CmdHit(int amount, NetConnection sender = null)
    {
        Hp -= amount;
    }

    [ClientRpc]
    public void RpcNotice(string text) { }

    [TargetRpc]
    public void TargetSync(NetConnection target = null) { }

    private void Update()
    {
        if (!IsClient || !IsClientReady) return;
        // 直接调用 CmdHit() 不会自动发包，必须走 SendCommand
        SendCommand(nameof(CmdHit), 10);
    }
}
```

场景搭建：

1. 场景里建一个空物体挂 `NetSync.NetworkManager`（设置 Port/Address/TransportKind）；
2. 业务物体挂 `NetSync.NetworkIdentity`（场景对象 `_netId` 填非 0，且服务端/客户端场景一致，例如 1）+ 你的 `NetworkBehaviour`；
3. 启动：

```csharp
var manager = NetworkManager.Singleton; // 或 GetComponent<NetworkManager>()
manager.TransportKind = NetTransportKind.WebSocket; // 默认 WebSocket；可切 Tcp / Kcp
manager.Port = 28800;
manager.Address = "127.0.0.1";

manager.StartLocal();   // 纯单机：服务器+本地客户端同对象，不占端口
manager.StartHost();    // 本地 Host + 监听，可接远端
manager.StartClient();  // 连远端
manager.StartServer();  // headless 专用服务器
```

运行时属性：`IsServer` / `IsClient` / `IsHost` / `IsOwner` / `IsClientReady` / `NetId`；生命周期回调：`OnStartServer` / `OnStartClient` / `OnStopServer` / `OnStopClient`。

## 与 Mirror 的差异

没有 IL 织入（weaver），因此：

- `[SyncVar]` 完全自动；
- RPC 必须通过基类方法发起：`SendCommand(nameof(CmdX), args...)`、`SendClientRpc(nameof(RpcX), ...)`、`SendTargetRpc(connectionId, nameof(RpcX), ...)`；
- `[Server]` / `[Client]` 在 RPC 分发时自动校验，直接调用请用 `InvokeGuarded(nameof(M), args...)` 或自行判断 `IsServer` / `IsClient`。

这样做的原因：服务端是纯 .NET（无 Unity 进程）、支持 HybridCLR 热更与 IL2CPP，源码可跨客户端/服务端共享。

## 传输层

| 传输 | 说明 |
| --- | --- |
| `WebSocketNetTransport`（默认） | RFC 6455 握手 + 二进制帧，客户端/服务端同一实现，主线程 Poll 驱动；支持 7/16/64 位帧长、分片、Ping/Pong/Close，单消息上限 8MB；wss:// 建议由 Nginx/LB 终止 TLS。**WebGL 下自动切到浏览器 WebSocket 桥接**（仅客户端，`Runtime/Plugins/WebGL/NetSyncWebSocket.jslib`），可直连原生服务端 / Fantasy Gate |
| `TcpNetTransport` | 4 字节小端长度前缀裸 TCP，本地/内网直连；8MB 帧长保护；可选握手令牌（`Token` / `HandshakeTokenValidator`，首帧发送） |
| `KcpNetTransport` | 可靠 UDP（KCP），延迟低于 TCP/WebSocket，适合实时对战；协议与参数对齐 Fantasy：包头 `[1B KcpHeader][4B ChannelId LE]`、Request/WaitConfirm/Confirm/RepeatChannelId/ReceiveData/Disconnect 握手、MTU 470、nodelay(1,5,2,1)、sndwnd 8192 / rcvwnd 65535、minrto 30ms；大消息自动分片重组，单消息上限 8MB；可选握手令牌（`Token` / `HandshakeTokenValidator`）；WebGL 不支持（UDP） |
| 自定义 | 实现 `INetTransport`（`StartServer/StartClient/Stop/SendToClient/SendToServer/Poll` + 三个事件）即可 |

所有传输都走主线程 `Poll()`，帧收发同步完成；`NetWorld.Tick()` 由 `NetworkManager.Update` 驱动（`Time.unscaledDeltaTime`）。`NetTransportKind`：`Tcp = 0`、`WebSocket = 1`、`Kcp = 2`（Unity `manager.TransportKind = NetTransportKind.Kcp`；服务端与客户端需同时用同一种传输，KCP 用同一端口号但走 UDP）。

> 传输层设计取各家所长：Mirror 风格的 `INetTransport` + `[SyncVar]/[Command]/[ClientRpc]` 开发体验；Fantasy 的 KCP 协议/参数、WebGL 浏览器 WebSocket 桥接、帧长上限与协议错误断连保护。

### 握手校验（票据 / 令牌）

专用服或网关可以在握手阶段拦截未授权连接：

```csharp
// WebSocket：校验请求目标（路径 + 查询串），返回 null 放行 / 非空字符串回 HTTP 401 并断开
var ws = new WebSocketNetTransport
{
    HandshakePathValidator = target => target.Contains("ticket=ok") ? null : "bad ticket",
};
world.StartServer(ws, port);
// 客户端：transport.Path = "/?ticket=ok"（Unity：manager.WebSocketPath = "/?ticket=ok"）

// KCP / TCP：校验客户端带来的 Token（KCP 在 RequestConnection 里，TCP 在首帧里），守卫返回 null 放行 / 非空拒绝
var kcp = new KcpNetTransport
{
    HandshakeTokenValidator = token => token == "ok" ? null : "bad ticket",
};
world.StartServer(kcp, port);
// 客户端：transport.Token = "ok"

// Unity 侧统一写法：
manager.PathValidator = target => ...;   // WebSocket
manager.TokenValidator = token => ...;   // Kcp / Tcp（拒绝原因会打日志，WebSocket 回 401，KCP 回 Disconnect，TCP 断开）
manager.WebSocketPath = "/?ticket=ok";   // 或 manager.Token = "ok"
```

## 源生成器

- 源码位于 `SourceGenerator~/`，编译产物 `Analyzer/NetSync.SourceGenerator.dll`（netstandard2.0，Roslyn 4.3.0，兼容 Unity 2022.3 编译器）。
- 重新编译（可选）：`cd SourceGenerator~ && dotnet build -c Release`，DLL 自动复制到 `Analyzer/`。
- 对 `partial` 类生成 `INetSyncGenerated`：
  - 字段读写直接访问字段（基元/string/struct/class 内联序列化，线格式与 `NetSerializer` 一致）；
  - hook 直接调用；
  - RPC 参数直接按方法 id switch 编解码，接收路径直接读参并调用（零 `object[]`、零 `MethodInfo.Invoke`）；
  - `NetList<T>` 元素内联序列化（如 `NetList<RoleNetState>` 不再逐元素反射装箱）。
- 非 partial 类：诊断 `NETSYNC001` 警告并自动回退反射；基类含 NetSync 成员时报 `NETSYNC003` 并回退。
- 字段顺序/方法 id 与反射元数据一致（SyncVar 字段按名称序数；RPC 按 名称 → 参数个数 → Kind），生成与反射两端可互通。

## 性能

- 稳态（无字段变化）：每行为复用 `ScratchWriter` 序列化比字节，无新分配；实测 2000 次 server+client tick 分配 **0 bytes**。
- 变化时才拷贝/发送；`NetWriter.WriteString` 零分配 UTF-8 编码。
- 接收端 `NetReader` 对 payload 做零拷贝切片。
- 仍保留的优化空间：变化时的消息 byte[] 分配（可接对象池）、赋值置脏标记（避免每 tick 全量序列化）。

## 目录结构

```
NetSync/
  package.json
  Runtime/
    NetSync.Runtime.asmdef (assembly name: NetSync)
    Core/                 纯 C#：NetWorld / NetObject / 序列化 / Tcp / WebSocket / Kcp / 源生成接口
    Core/Kcp/             KCP C# 移植（源自 Fantasy / skywind3000 kcp，见 THIRD_PARTY_NOTICES.md）
    Plugins/WebGL/        浏览器 WebSocket 桥接（NetSyncWebSocket.jslib）
    Unity/                NetworkManager / NetworkIdentity / NetworkBehaviour
    link.xml              IL2CPP 保留
  THIRD_PARTY_NOTICES.md  第三方开源声明（Fantasy-Next / KCP）
  Analyzer/
    NetSync.SourceGenerator.dll (+ .meta RoslynAnalyzer)
  SourceGenerator~/       生成器源码与 csproj（~ 目录 Unity 忽略）
  Samples~/Basic/         示例
```

## 验证

仓库 `RollsRoyceClient/Tools/NetSyncVerify`（纯 .NET 控制台，引用 `Runtime/Core` 与源生成器）覆盖：

```bash
cd RollsRoyceClient/Tools/NetSyncVerify
dotnet run -c Release
# NetSync verify: 83 passed, 0 failed
#[perf] steady state 2000 ticks (server+client) allocated=0 bytes
```

覆盖内容：序列化往返、Local 单机、Server+Client 回环（SyncVar/hook/Command/ClientRpc/TargetRpc）、动态 Spawn/Despawn、`[Server]`/`[Client]` 守卫与 `requiresAuthority`、真实 TCP（含握手令牌）、真实 WebSocket（含 >64KB 大帧、路径票据校验）、真实 KCP（握手、SyncVar/Command/RPC、>MTU 分片大消息、令牌校验）、源生成器快速路径、稳态零分配。
