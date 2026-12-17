# Basic Sync Sample

1. Add `NetSync.NetworkManager` to a scene object.
2. Add `NetSync.NetworkIdentity` (`_netId = 1`) + `PlayerNet` component to a scene object.
3. Press Play in Host/Local mode and modify `Hp` on the server side; or call `SendCommand` from client Update.
4. See `PlayerNet.cs` for `[SyncVar]` hook / `NetList<T>` / `[Command]` / `[ClientRpc]` / `[TargetRpc]` usage.
