# Changelog

## 1.4.0
- 新增可选传输层能力 `IClientBroadcaster.SendToClients(connectionIds, payload)`：`NetWorld` 广播时一次交给传输层，需要再打包的传输层可以只打包一次。没有实现它的传输层行为不变。

## 1.3.3
- `FrameSyncRpcEndpoint` 支持“外部承载模式”：新增无参构造、`AttachSink`、`Channel`、`Update(float)` 并实现 `IFrameSyncBehaviourHost`，可作为 `FrameSyncChannel` 的 `rpcTarget` 给纯 .NET 服务端复用（RollsRoyce BattleServer 的 `FrameSyncHostBehaviour` 副本已删除，统一使用本类型）。
- 保持与 Unity `FrameSyncBehaviour` 相同的方法表（补全 `RpcTimeAdjust`），固定按方法名+签名排序的 RPC ID 两端一致。
- 验证工程迁入本仓库 `Tests~/NetSyncVerify`（`dotnet run -c Release`，575 项核心用例）；业务帧同步重连用例保留在 RollsRoyceClient 的 `Tools/NetSyncVerify`。

## 1.3.1
- 修复：新连接同步时始终按当前字段值重新捕获基线，避免空闲期残留状态发给新连接。
- 补正 `package.json` 版本号（此前 v1.3.1 tag 漏改 `version`，Unity 包面板仍显示 1.3.0）。

## 1.3.0
- 新增 `NetSync.FrameSync` 业务无关诊断工具（`Runtime/Core/FrameSync/FrameSyncSnapshot.cs`）：
  - `FrameSyncSnapshot`：字段级确定性状态快照容器（`Frame` / `Hash` / `Paths` / `Values`），支持 `ToText`、`ToCompactText`、`Encode` / `TryDecode`；
  - `FrameSyncSnapshot.Diff(server, local, maxLines)`：两份同帧快照按路径 Ordinal 归并输出字段级差异（缺失字段输出 `<absent>`），`FrameSyncSnapshotDiff.ToInlineSummary()` 生成日志内联摘要；
  - `FrameSyncSnapshotRing`：固定容量环形缓存，按帧回查最近快照；
  - `FrameSyncCheckpointCodec`：通用检查点信封（`frame + stateHash + 业务 payload`），业务可放完整状态或重放种子（StartPayload）。
- 通用层不依赖具体业务状态类型；RollsRoyce 战斗层 `BattleFrameDiagnostics` 仅保留 `BattleRoom` 字段抽取/确定性重放，快照容器、diff、环形缓存、检查点编解码统一引用本仓库实现。
- `Tools/NetSyncVerify`：新增快照编解码/字段级 diff/环形缓存/检查点信封用例，合计 591 项通过。

## 1.2.2
- 预测回滚修复：
  - `_lastAuthorityInputs` 在权威 bundle 确认/正常执行/追帧后都会更新（此前只在预测不一致回滚分支更新，导致其他槽位输入变化时反复无谓回滚）；载荷未变化时复用原缓冲，零分配。
  - `_predictionHookWarned` 仅用于每局提示，不再作为永久禁用开关；`StartMatch` / `ResetForNewMatch` / `ApplyStart` 复位。中途注入 `CaptureState/LoadState` 可自动启用预测，并在预测前自动补种初始快照。
  - `CaptureState` 返回值入库前拷贝，避免业务复用缓冲区导致历史回滚快照被覆盖。
  - `RemoveSnapshotsUpTo` 保留仍被未确认预测帧引用的快照，乱序权威 bundle 到达不会误删快照触发 `ResyncExhausted`。
  - 回滚结束后补发 `MaybeSendConfirmedProgress`（补心跳/检查点）。
  - `StartMatch` 清理回放状态，回放后复用同一通道可正常开局。
- 性能优化：RepeatLast 历史载荷/补齐 filler 复用缓冲（无每帧拷贝）；预测 bundle 共享不可变载荷；`PredictionFrames=0` 时 Lockstep 提交不再维护 `_ownInputByFrame` 拷贝。
- 健壮性：`FrameSyncCodec.DecodeBundles/DecodeInputs` 增加 count 不超过剩余字节的长度校验；`FrameSyncReplay` Encode/Decode 统一 blob 上限；`FixQuaternion.Rotate` 文档修正；`NETSYNC103` 兼容 `Net-Sync` 仓库目录名。
- NSD002 `MathToFixedCodeFixProvider`：仅在与 `FixedMath` 兼容的实参/上下文提供修复（拒绝 `float/double/decimal` 实参及 `double/float/int` 结果上下文），避免生成编译不过的代码；单测增加修复后可编译校验。
- `Tools/NetSyncVerify`：新增多槽位权威输入更新、中途注入钩子、共享 CaptureState 缓冲、乱序权威帧快照保留、`StartMatch` 清回放、Codec 恶意 count、CodeFix 兼容性/编译校验等用例，合计 573 项通过；重新构建两个 Analyzer DLL。

## 1.2.1
- 修复 `NETSYNC103` 误报：`Runtime/Core` 判定收紧为 NetSync 包自身（本地 `NetSync/Runtime/Core`、UPM `PackageCache/com.netsync.framework@*/Runtime/Core` 或包内相对路径 `Runtime/Core/`），不再误伤业务工程里同名的第三方目录（如 `Assets/Plugins/FancyScrollView/Sources/Runtime/Core/`）；重新构建并发布两个 Analyzer DLL。

## 1.2.0
- 帧时钟对齐：新增 `FrameSyncOptions.TimeAdjustIntervalFrames`（`Default` 为 20 = 1s@50ms，0 关闭）与 `RpcTimeAdjust(expectedLocalFrame, serverElapsedMs)`；客户端按 lag 微调帧间隔（clamp 0.8x~1.33x TickMs）平滑收敛节拍；暴露 `CurrentTickIntervalMs`。RollsRoyce `FrameSyncRunner` 已启用（Relay 20 帧）。
- Lockstep 缺输入补齐：新增 `FrameSyncMissingInputPolicy`（`Empty` 默认 / `RepeatLast` 沿用该槽位上一已关闭帧输入，idle 空帧同样补齐）；补充关帧计时语义注释（`_closeWaitMs` 仅统计当前队首帧等待时间）。
- 确定性数学扩展：新增 `FixVector2` / `FixVector3` / `FixQuaternion` / `FixMatrix3x3`；`FixedMath` 新增 `Atan/Asin/Tan/Lerp/Clamp/Clamp01/Repeat/DeltaAngle`；`DeterministicRandom` 新增 `State0/State1`、`GetState/SetState`、`Clone()`。
- 分析器增强：`NetSyncUsageAnalyzer`（`NETSYNC101` SyncVar 禁网络实体引用、`NETSYNC102` RPC 参数/返回值禁网络实体引用、`NETSYNC103` `Runtime/Core` 禁 UnityEngine）；`DeterminismAnalyzer` NSD002 新增 `Math.PI`/`MathF.PI`，并新增 `MathToFixedCodeFixProvider` 自动把 `Math.*` 映射为 `FixedMath.*`（IDE CodeFix）。
- Lockstep 可选预测回滚：`FrameSyncOptions.PredictionFrames`（默认 0 关闭，需业务 `CaptureState/LoadState`，要求 `PredictionFrames <= WaitInputTimeoutFrames`）：客户端预测至多 N 帧，权威 bundle 到达逐槽位比对载荷；一致确认，不一致 `OnRollback(frame)` → `LoadState(frame)` → 权威帧重放 + 后续帧重预测；新增 `IsRollingBack` / `AuthorityLocalFrame` / `OnRollback`。
- 录像/回放：新增 `FrameSyncReplay` / `FrameSyncReplaySnapshot` 与 `FrameSyncCodec` 级编解码（`Encode/Decode`）、服务端 `CreateReplay(endFrame?, snapshots?)`、任意端 `StartReplay / StepReplay / SeekReplay / StopReplay / IsReplay / ReplayEndFrame`（向后跳依赖 `<= target` 的快照 + `LoadState`）。
- `Tools/NetSyncVerify`：新增帧时钟对齐、RepeatLast、预测确认/回滚、录像回放/跳帧、向量/四元数/矩阵/随机状态、NETSYNC101~103 与 NSD002 CodeFix 用例，合计 530 项通过；重新构建 `Analyzer/NetSync.SourceGenerator.dll` 与 `Analyzer/NetSync.Determinism.Analyzer.dll`。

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
