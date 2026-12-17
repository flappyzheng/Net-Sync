# 常见写法的 Recipe

所有例子都假设业务类 `partial` 且挂了 NetSync 特性。

## 1. 单机 / 联机共用一套代码

```csharp
public sealed partial class PlayerNet : NetworkBehaviour
{
    [SyncVar] public int Hp = 100;

    public override void OnStartServer() { /* 服务器：填初始值 / 读房间配置 */ }
    public override void OnStartClient()  { /* 双方：刷新表现（Host 也会走这里） */ }

    private void Update()
    {
        if (!IsClient || !IsClientReady) return;
        if (Input.GetKeyDown(KeyCode.Space)) SendCommand(nameof(CmdJump));
    }

    [Command(requiresAuthority = false)]
    private void CmdJump()
    {
        // 服务器逻辑（Host/Local 时就是本地同一实例）
        Hp -= 1;
    }
}
```

启动方式由入口决定：单机 `StartLocal()`，房主 `StartHost()`，专用服 `StartServer()`，客机 `StartClient()`（`BattleNetworkModeManager` 这类入口按设置/大厅下发切换）。**业务类里不要判断“是不是单机”**，只判断 `IsServer` / `IsClient`。

## 2. 状态 vs 事件

| 需求 | 用 | 示例 |
| --- | --- | --- |
| 持续存在的数值/列表 | `[SyncVar]` | 血量、回合、位置、玩家列表 `NetList<T>` |
| 改变后的表现（飘字/特效） | `[SyncVar(hook=...)]` 或 `[ClientRpc]` | `OnHpChanged(old, new)` |
| 瞬时事件（播提示/加一个特效） | `[ClientRpc]` | `SendClientRpc(nameof(RpcNotice), "x")` |
| 只发给某个玩家（自己的奖励/快照） | `[TargetRpc]` | `SendTargetRpc(connId, nameof(TargetSync))` |
| 客户端输入/请求 | `[Command]` | `SendCommand(nameof(CmdSubmitLineup), ids, grids)` |

原则：**状态用 SyncVar（断线/中途加入自动对齐），事件用 Rpc（不要塞进 SyncVar）**。

## 3. Command 拿发送方

```csharp
private readonly Dictionary<int, PlayerNet> _byConnection = new();

[Command(requiresAuthority = false)]
private void CmdSetName(string name, NetConnection? sender = null)
{
    if (sender == null) return;
    // sender.Id 是传输层连接号，可用来映射玩家 / 校验权限
    Name = name;
}
```

`requiresAuthority = true` 时框架检查 `sender.Id == Identity.OwnerConnectionId`：只有 spawn 时传了 `ownerConnectionId` 的动态对象（或手动设置 Owner）才有 owner；场景对象默认 owner 为 -1。

## 4. 动态对象（prefab 注册 / 生成 / 销毁）

```csharp
// 启动前：注册 prefab（prefab 根挂 NetworkIdentity，_prefabKey 与 key 一致）
NetSync.NetworkManager.RegisterPrefab("bullet", bulletPrefab);

// 服务器：
var net = new BulletNet();
var obj = World.SpawnDynamic("bullet", new object[] { net }, ownerConnectionId: senderId);
sendToClientId = senderId;

// 服务器销毁：
World.DespawnObject(obj);
```

纯 .NET 测试用 `world.PrefabSpawnHandler = (netId, key) => new object[] { new BulletNet() };` 代替 Unity 实例化。

## 5. 中途加入 / 重连后的对齐

- `OnStartClient()` 中，场景对象的 `[SyncVar]`/`NetList<T>` 已经是服务器当前值（`NetworkManager` 在客户端连接后发全量状态），在这里重建表现即可；
- 客户端主动要一次全量快照：发 `[Command]`（如 `CmdRequestSnapshot`），服务器 `SendTargetRpc(sender.Id, nameof(TargetSnapshot))` 回一个只发给该连接的完整数据；
- 玩家断线重连属于业务层：连接断了 `Command`/`ClientRpc` 自然失效；重连后重新 `StartClient` 或重新绑定连接即可。Host 的本地连接 id 恒为 0。

## 6. 服务端固定节奏逻辑（回合/冷却）

NetSync 的 `Tick` 只负责收包与 50ms 同步检查，**不推进你的游戏逻辑**。服务端自己在 `FixedUpdate` / 循环里用累加器按业务步长推进（例如 50ms 一步）：

```csharp
private double _acc;
private void FixedUpdate() // Unity 服务端（含专用服）
{
    if (!IsServer) return;
    _acc += Time.fixedDeltaTime * 1000.0;
    while (_acc >= 50.0) { _acc -= 50.0; StepLogic(); }
}
```

## 7. 自定义传输（WebGL / 现有房间通道）

实现 `INetTransport`，把“可靠有序消息帧”映射到你的通道即可（WebSocket、KCP、Fantasy 房间消息、浏览器 JS 插件等）：

```csharp
public sealed class MyTransport : INetTransport
{
    public event Action<int>? ClientConnected;
    public event Action<int>? ClientDisconnected;
    public event Action<int, byte[]>? DataReceived;
    public bool IsServerActive => ...;
    public bool IsClientActive => ...;
    public bool IsClientConnected => ...;
    public void StartServer(int port) { ... }
    public void StartClient(string host, int port) { ... } // 客户端事件里 connId 恒为 0
    public void Stop() { ... }
    public void SendToClient(int connectionId, byte[] payload) { ... }
    public void SendToServer(byte[] payload) { ... }
    public void Poll() { /* 只在这里派发上面三个事件 */ }
}
```

Unity 侧把 `NetworkManager.CreateTransport()` 换掉，或在纯 .NET 里 `world.StartServer(myTransport, port)`。内置 WebSocket 已支持 WebGL（见 `NetSyncWebSocket.jslib`）；`TcpNetTransport` / `KcpNetTransport` 在 WebGL 下抛 `NotSupportedException`，WebGL 需要其它通道（如 Fantasy 房间消息）时再实现适配器。

## 8. 不进 Unity 先测业务逻辑（推荐）

纯 .NET 控制台 / xUnit 里用两个 `NetWorld` + 内存回环传输（或 `StartLocal()`）跑完整流程，改逻辑秒级验证。模板看 `RollsRoyceClient/Tools/NetSyncVerify/Program.cs`（`LoopbackNet`、Server+Client 回环、Spawn、守卫、TCP/WebSocket/KCP、零分配断言）。

```csharp
// Local：一个 world 同时是 server+client，最像单机
var world = new NetWorld();
world.StartLocal();
var p = new PlayerNet();
world.RegisterSceneObject(1, new object[] { p });
world.Tick(0.06);            // 触发一次同步（Host/Local 本地 hook 也会触发）
// 改字段 → Tick 观察 hook；发 Command → world.SendCommand(p, nameof(...))
```
