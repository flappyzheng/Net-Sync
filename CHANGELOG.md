# Changelog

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
