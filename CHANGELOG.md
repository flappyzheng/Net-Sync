# Changelog

## 1.1.0
- 帧同步框架 `NetSync.FrameSync`（纯 C# Core，Unity/无缝托管服务端共用）：
  - `FrameSyncOptions`（Relay / Lockstep 策略、TickMs 校验 `[16,100]` 且 `1000 % TickMs == 0`、默认值见 `FrameSyncOptions.Default`）
  - `FrameSyncChannel<TInput>`：输入定序、Lockstep 关帧/超时补空/空帧关闭、Relay 广播按 Seq 有序投递、帧日志 `FrameSyncLog`、检查点缓存（保留最新 2 个）、心跳/checksum 事件 `OnChecksumMismatch`、`RequestResync`、断线恢复 Delta/Checkpoint/Full、槽位绑定与 playerKey 重连换连接、`RebindWorld`
  - `FrameSyncCodec` 固定线格式编解码；`FrameSyncRpcEndpoint` 保留 RPC 方法名（§4.9）
  - Unity 侧 `FrameSyncBehaviour`（`[DefaultExecutionOrder(100)]`、保留 RPC 转发、断线事件、`NetWorld.Active` 变化自动 `RebindWorld`）与可选 `FrameSyncNetworkManager`
  - `NetWorld` 新增（向后兼容）：`ClientConnected` / `ClientDisconnected` / `OnClientDisconnected` 事件、`Connections`、`DisconnectConnection(int)`；`INetTransport` 可选 `IClientConnectionCloser`
- 可选确定性工具 `NetSync.Determinism`：
  - `Fix64`（Q32.32 定点、四 32×32 乘法、128÷64 长除、Floor/Round/ToInt、Parse(InvariantCulture+BigInteger)、ToFixed2String 半数远离零）
  - `FixedMath`（整数逐位 Sqrt、固定迭代 CORDIC Sin/Cos/Atan2/Acos，不调用 System.Math）
  - `DeterministicRandom`（xorshift128+，SplitMix64 种子派生，固定测试向量）、`DeterministicAttribute` / `DeterministicDataAttribute`
  - Roslyn Analyzer `DeterminismAnalyzer~/` → `Analyzer/NetSync.Determinism.Analyzer.dll`（NSD001~NSD007，仅对 `[assembly: NetSync.Determinism.Deterministic]` 程序集生效）
- `Tools/NetSyncVerify`：新增 frame sync 全语义用例（25 组）+ Fix64/FixedMath/Random/Analyzer 用例，合计 347 项通过

## 1.0.3
- 重新构建并发布源生成器 `Analyzer/NetSync.SourceGenerator.dll`（与 `SourceGenerator~/NetSyncGenerator.cs` 对齐）；功能同 1.0.2，升版本号便于 UPM 识别更新

## 1.0.2
- KCP transport: `KcpNetTransport` (`NetTransportKind.Kcp = 2`) — reliable UDP, protocol & parameters modeled on Fantasy (5-byte `[KcpHeader][ChannelId LE]` header, Request/WaitConfirm/Confirm/RepeatChannelId/ReceiveData/Disconnect handshake, MTU 470, nodelay 1/5/2/1, windows 8192/65535, minrto 30ms); large messages fragmented automatically; `Token` / `HandshakeTokenValidator` optional handshake check
- TCP transport: optional token handshake (`Token` / `HandshakeTokenValidator`, sent as first frame), 8MB frame length guard (invalid length closes connection, same spirit as Fantasy's outer packet parser)
- WebSocket transport: WebGL browser bridge (`Runtime/Plugins/WebGL/NetSyncWebSocket.jslib`) so WebGL clients can connect to native `WebSocketNetTransport` / Fantasy Gate; native implementation unchanged (zero dependency, works on pure .NET server)
- Unity `NetworkManager`: `Token` / `TokenValidator`, `NetTransportKind.Kcp`
- Third-party notices (`THIRD_PARTY_NOTICES.md`): Fantasy-Next (MIT) KCP port & WebGL bridge

## 1.0.1
- `WebSocketNetTransport.HandshakePathValidator` / `NetworkManager.PathValidator`: optional server-side WebSocket handshake validation (return non-empty reason → HTTP 401 + close), client `Path` / `WebSocketPath` supports query strings (e.g. `/?ticket=...`)
- AI skill: `Plugins~/netsync/` (`SKILL.md` + `references/`, install instructions in `Plugins~/netsync/README.md`)

## 1.0.0
- `[SyncVar]` / `[Command]` / `[ClientRpc]` / `[TargetRpc]` / `[Server]` / `[Client]` attributes
- `NetList<T>`, `NetWriter` / `NetReader`, `NetSerializer` (reflection fallback)
- `NetWorld` with Local / Host / Client / Server modes, dynamic spawn/despawn, lifecycle hooks
- `WebSocketNetTransport` (RFC 6455) and `TcpNetTransport`
- Unity layer: `NetworkManager`, `NetworkIdentity`, `NetworkBehaviour`
- Roslyn source generator: partial-class fast path (inline primitive/struct/list sync, typed RPC args, zero-alloc receive)
- Zero-allocation steady-state sync tick, zero-copy sync payload slice
- Standalone UPM package layout with analyzer DLL and samples
