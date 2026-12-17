# Changelog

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
