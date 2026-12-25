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

## 帧同步（NetSync.FrameSync）

状态同步与帧同步互不依赖，由接入项目在开局前自行选择；帧同步模式下服务端只做定序/定帧/转发/帧日志/检查点/重连响应，**不运行模拟逻辑**，客户端在 `OnLocalFrameAdvanced` 回调里本地确定性 Step。

```csharp
using NetSync.FrameSync;

// 1) 服务端（Server / Host）：选项 + 通道
var options = FrameSyncOptions.Default;
options.Policy = FrameSyncPolicy.Relay;       // 或 Lockstep
options.TickMs = 50;                          // 要求 [16,100] 且 1000 % TickMs == 0
options.MaxPlayers = 2;
var channel = new FrameSyncChannel<MyInput>(world, options);
channel.ResolvePlayerKey = connId => LoginIdOf(connId); // 可选：重连按业务身份找回槽位

// 2) 客户端：同一份通道类型（Unity 中用 FrameSyncBehaviour 承载保留 RPC）
//    Unity: new FrameSyncChannel<MyInput>(world, options, frameSyncBehaviour)
channel.OnMatchStart += (startFrame, startPayload, selfSlot) => { /* 用 startPayload 初始化本地模拟 */ };
channel.OnLocalFrameAdvanced += frame => { /* 同步调用一次 Step(TickMs)；回调内 channel.LocalFrame 仍是旧值 frame */ };
channel.OnRelayInput += input => { /* 按服务端 Seq 顺序应用输入 */ };
channel.OnFrameBundle += bundle => { /* Lockstep 某帧输入集（含空输入/补空） */ };
channel.OnPhaseChanged += phase => { };
channel.OnChecksumMismatch += (frame, slotA, slotB, hashA, hashB) => { /* 仅通知，策略由业务决定 */ };
channel.OnResyncExhausted += reason => { /* ResumeFailed / ResyncExhausted / ProtocolError */ };
channel.CaptureState = frame => /* 返回可恢复的字节快照；null=不支持检查点 */ null;
channel.LoadState = (frame, state) => { /* 恢复状态，不得调 Step */ };
channel.ComputeStateHash = () => /* uint 状态哈希 */ 0u;

// 3) 驱动（Unity 由 FrameSyncBehaviour.Update 自动调用；必须晚于 NetWorld.Tick/Poll）
channel.StartMatch(0, startPayload);          // 服务端
channel.Tick(deltaSeconds);                   // 服务端计时 + 客户端帧推进
channel.Submit(input);                        // Relay 立即发；Lockstep 目标 = LocalFrame + InputDelay
channel.SubmitForFrame(target, input);        // 仅 Lockstep，target >= LocalFrame + 1
// 重连：重建 NetWorld 后 channel.RebindWorld(world); 连接就绪后 channel.OnTransportConnected();
```

要点与约束：

- **帧执行契约**：`LocalFrame` = 已完成 Step 次数 = 下一待执行帧号；执行帧 `F` 顺序：投递输入 → `OnFrameLocalFrameAdvanced(F)`（业务同步 Step 一次）→ 回调返回后 `LocalFrame = F + 1` → 按间隔发心跳/checksum/checkpoint。
- **Relay 约束**：输入到达时各端 `LocalFrame` 可能不同，业务必须保证输入与模拟时间无关；Lockstep 由服务端关闭帧（收齐全部在线槽位 / 超时补空 / 空帧按 TickMs 关闭），客户端未收到该帧 bundle 不得推进。
- **帧时钟对齐（`TimeAdjustIntervalFrames`，默认 `Default` 为 20 = 1s@50ms，`0` 关闭）**：服务端每 K 个逻辑帧向全体客户端下发 `RpcTimeAdjust(expectedLocalFrame, serverElapsedMs)`；客户端按 `lag = expectedLocalFrame - LocalFrame` 微调帧间隔（`TickMs - lag*TickMs/K`，clamp 到 `0.8x~1.33x` TickMs，例如 50ms → 40~66ms）做时间膨胀，平滑收敛节拍，不跳帧；`CurrentTickIntervalMs` 可读当前生效间隔。
- **缺输入补齐（`MissingInputPolicy`）**：`Empty`（默认，超时补空）/ `RepeatLast`（移动端丢包场景沿用该槽位上一已关闭帧的输入；第一帧无历史仍补空；idle 空帧同样补齐）。
- **输入预测 + 回滚（Lockstep 可选，`PredictionFrames` 默认 0 关闭）**：需要业务提供 `CaptureState` / `LoadState`；客户端在权威 bundle 未到时按 `LatestAuthorityInputs + 自己的 _ownInputByFrame` 预测至多 `PredictionFrames` 帧；权威 bundle 到达后逐槽位比对载荷，一致则确认，不一致触发 `OnRollback(frame)` → `LoadState(frame)` → 用权威输入重放该帧并重预测后续帧（重放期间 `OnFrameBundle` / `OnLocalFrameAdvanced` 会再次触发，`IsRollingBack=true`）。要求 `PredictionFrames <= WaitInputTimeoutFrames`。
- **录像 / 回放**：服务端 `CreateReplay(endFrame?, snapshots?)` 导出 `FrameSyncReplay`（StartPayload + 每帧输入 + 可选快照），`Encode()` / `Decode()` 固定线格式；任意端 `StartReplay(replay)` 进入回放（触发 `OnMatchStart`，不走网络/心跳/检查点），`StepReplay()` 逐帧重放，`SeekReplay(target)` 向前逐帧重放、向后用 `<= target` 的最近快照 + `LoadState` 跳转，`StopReplay()` 退出。
- **字段级快照与诊断工具（业务无关容器）**：`FrameSyncSnapshot`（`Frame` / `Hash` / 排序后的 `Paths`+`Values`，支持 `ToText()`、`ToCompactText()`、`Encode()` / `TryDecode()`）、`FrameSyncSnapshot.Diff(server, local, maxLines)`（按路径 Ordinal 归并输出 `path: server=... local=...` 字段级差异）、`FrameSyncSnapshotRing`（固定容量按帧回查环形缓存）、`FrameSyncCheckpointCodec`（`frame + stateHash + 业务 payload` 检查点信封）。业务只负责把确定性状态展平成字段/实现 `CaptureState`/`LoadState`，框架不感知具体玩法状态类型。
- **断线重连**：默认从本地 `LocalFrame` 续追（Delta）；本地状态丢失或日志被 `LogRetentionFrames` 裁剪才回退 `Checkpoint`（取最新检查点 ≤ 目标帧）→ `Full`（`RpcFrameStart` 重发 startPayload + 全量帧）。
- **保留 RPC 方法名**：`CmdSubmitInput` / `CmdSubmitInputForFrame` / `CmdFrameHeartbeat` / `CmdSubmitCheckpoint` / `CmdResumeRequest` / `RpcFrameStart` / `RpcFrameRelay` / `RpcFrameBundle` / `RpcFrameHeartbeat` / `RpcTimeAdjust` / `RpcPhaseChanged` / `RpcResumeResponse` / `RpcFrameDelta` / `RpcRequestCheckpoint` / `RpcResyncRequired` / `RpcMatchAbort`（业务自定义 RPC 请避开）。
- **Unity**：`FrameSyncBehaviour` 标 `[DefaultExecutionOrder(100)]`，晚于 `NetworkManager.Update(0)` 保证本帧收包先 Poll 再 Tick；挂在带 `NetworkIdentity` 的场景对象上；`NetWorld.Active` 变化时自动 `RebindWorld` 并保留 `LocalFrame`/本地状态。
- **Local/Host 单进程**：`NetWorld.StartLocal()`/Host 本地连接 `0` 走同进程内联分发，事件不重复触发。
- **编码**：`FrameSyncCodec` 固定线格式（`int count; count × { int frame; int inputCount; inputs... }`）；协议版本 `FrameSyncOptions.ProtocolVersion = 1` 写入 `RpcFrameStart` 头部，两端不一致拒绝开局。

## 确定性工具（NetSync.Determinism，可选）

帧同步一致性由接入项目负责；框架提供可直接复用的定点数学 + 编译期检查，与 `FrameSyncChannel` 解耦（不强制使用）。

```csharp
using NetSync.Determinism;

var a = Fix64.Parse("1.5");                 // InvariantCulture + BigInteger 精确解析，不经 double
var b = FixedMath.Sqrt(a);                  // 整数逐位开方
var s = FixedMath.Sin(a);                   // 固定迭代 CORDIC
var rng = new DeterministicRandom(seed);    // xorshift128+；SplitMix64 种子派生
var u = rng.NextUnitFix64();                // [0,1)
var str = a.ToFixed2String();               // 半数远离零
```

- `Fix64`：Q32.32，范围 `[-2^31, 2^31)`，溢出/除零抛异常；`*` 为 4 个 32×32 拆解 64×64→128 位右移 32 向零截断；不提供 `double/float → Fix64` 转换。
- `FixedMath`：`Sqrt`（整数逐位开方）、`Sin/Cos/SinCos`、`Atan2/Atan/Asin/Acos`（固定迭代 CORDIC）、`Tan`、`Floor/Round/Ceiling`、`Lerp/Clamp/Clamp01/Repeat/DeltaAngle`。
- `FixVector2` / `FixVector3` / `FixQuaternion` / `FixMatrix3x3`：确定性向量/四元数/3x3 矩阵（`Normalized`、`Dot`、`Cross`、`Lerp`、`Rotate`、`FromAxisAngle`、`FromEuler`、`CreateFromQuaternion`、`Transform` 等）。
- `DeterministicRandom`：`GetState(out s0, out s1)` / `SetState(s0, s1)` / `Clone()` 可随业务快照保存恢复随机序列；`State0/State1` 只读访问。
- 编译期确定性检查：`DeterminismAnalyzer~/` 构建产物 `Analyzer/NetSync.Determinism.Analyzer.dll`（`.meta` 标 `RoslynAnalyzer`）。仅对带 `[assembly: NetSync.Determinism.Deterministic]` 的程序集生效；NSD002 自带 CodeFix（`Math.Sqrt/Abs/Min/Max/Sign/Floor/Round/Ceiling/Sin/Cos/Tan/Atan/Atan2/Asin/Acos` 与 `Math.PI` → `FixedMath.*`，仅 IDE 内生效）：

| ID | 级别 | 规则 |
|---|---|---|
| NSD001 | Error | `float` / `double` / `decimal` 类型（字段/属性/局部/参数/返回/泛型实参） |
| NSD002 | Error | `System.Math` / `MathF` / `Random`、`DateTime.Now/UtcNow/Today`、`DateTimeOffset.Now/UtcNow`、`Stopwatch`、`Environment.TickCount*`、`Guid.NewGuid()`、`System.Threading.*` / `Tasks.*` |
| NSD003 | Error | 未显式 `InvariantCulture` 的数值 `Parse` / `TryParse` / `ToString` / `string.Format` |
| NSD004 | Warning | `foreach` / `Keys` / `Values` 遍历 `Dictionary<,>` / `HashSet<>`（上一行 `// deterministic-allow: 原因` 豁免） |
| NSD005 | Error | `string.GetHashCode()` |
| NSD006 | Error | `unsafe` / `DllImport` / `Marshal.*` 等平台相关代码 |
| NSD007 | Error | `[DeterministicData]` 类型含上述禁止类型 |

帧同步相关编译期检查（`NetSync.SourceGenerator.dll` 内置 `NetSyncUsageAnalyzer`）：

| ID | 级别 | 规则 |
|---|---|---|
| NETSYNC101 | Error | `[SyncVar]` 字段类型不得引用网络实体（`NetworkBehaviour` / `NetworkIdentity` / `UnityEngine.Object` / `GameObject` / `Component` / `MonoBehaviour` / `Transform` / `ScriptableObject`，含集合泛型实参与数组元素） |
| NETSYNC102 | Error | `[Command]` / `[ClientRpc]` / `[TargetRpc]` 方法参数或返回值不得引用上述网络实体 |
| NETSYNC103 | Error | NetSync 包自身 `Runtime/Core/` 目录下的纯 C# 源码禁止引用 `UnityEngine`（`using UnityEngine*` 或 `UnityEngine.*` 类型；不匹配业务工程里其它同名 `Runtime/Core` 目录） |

## 目录结构

```
NetSync/
  package.json
  Runtime/
    NetSync.Runtime.asmdef (assembly name: NetSync)
    Core/                 纯 C#：NetWorld / NetObject / 序列化 / Tcp / WebSocket / Kcp / 源生成接口
    Core/Kcp/             KCP C# 移植（源自 Fantasy / skywind3000 kcp，见 THIRD_PARTY_NOTICES.md）
    Core/FrameSync/       帧同步：Options / Types / Codec / Log / RpcEndpoint / Channel / Replay / Snapshot（字段级快照/diff/环形缓存/检查点信封）
    Core/Determinism/     Fix64 / FixedMath / FixVector2 / FixVector3 / FixQuaternion / FixMatrix3x3 / DeterministicRandom / 属性
    Plugins/WebGL/        浏览器 WebSocket 桥接（NetSyncWebSocket.jslib）
    Unity/                NetworkManager / NetworkIdentity / NetworkBehaviour / FrameSyncBehaviour / FrameSyncNetworkManager
    link.xml              IL2CPP 保留
  THIRD_PARTY_NOTICES.md  第三方开源声明（Fantasy-Next / KCP）
  Analyzer/
    NetSync.SourceGenerator.dll (+ .meta RoslynAnalyzer)
    NetSync.Determinism.Analyzer.dll (+ .meta RoslynAnalyzer)
  SourceGenerator~/       生成器源码与 csproj（~ 目录 Unity 忽略）
  DeterminismAnalyzer~/   确定性分析器源码与 csproj（~ 目录 Unity 忽略）
  Samples~/Basic/         示例
```

## 验证

本仓库 `Tests~/NetSyncVerify`（纯 .NET 控制台，引用 `Runtime/Core` 与源生成器）覆盖框架核心与帧同步/确定性/分析器用例（业务重连用例见 `RollsRoyceClient/Tools/NetSyncVerify`）：

```bash
cd NetSync/Tests~/NetSyncVerify
dotnet run -c Release
# NetSync verify: 575 passed, 0 failed
#[perf] steady state 2000 ticks (server+client) allocated=0 bytes
#[perf] FrameSync steady state client ticks allocated=0 bytes
```

覆盖内容：序列化往返、Local 单机、Server+Client 回环（SyncVar/hook/Command/ClientRpc/TargetRpc）、动态 Spawn/Despawn、`[Server]`/`[Client]` 守卫与 `requiresAuthority`、真实 TCP（含握手令牌）、真实 WebSocket（含 >64KB 大帧、路径票据校验）、真实 KCP（握手、SyncVar/Command/RPC、>MTU 分片大消息、令牌校验）、源生成器快速路径、稳态零分配；帧同步（Relay/Lockstep/InputDelay/超时补空/RepeatLast 补齐/帧时钟对齐 TimeAdjust/断线 Delta/Checkpoint/Full/日志裁剪/校验和事件/RequestResync/槽位重连/RebindWorld/Pause-Resume/Codec/稳态零分配/预测确认与回滚重预测/录像导出编解码与回放跳帧/字段级快照编解码-diff-环形缓存-检查点信封）；Fix64/FixedMath/FixVector2/FixVector3/FixQuaternion/FixMatrix3x3/DeterministicRandom 测试向量与状态存取；Analyzer NSD001~NSD007（含 NSD002 CodeFix）与 NETSYNC101~103 正反例。
