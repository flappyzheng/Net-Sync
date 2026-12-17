# 纯 .NET 服务端复用

`Runtime/Core` 不依赖 UnityEngine（netstandard2.1 / C# 9，可被 net10.0 服务端引用）。业务类写一份，Unity 客户端与 .NET 服务端共用同一份源码。

## 1. 引用 Core

包内 `Server~/NetSync.Core.csproj` 已经把 `../Runtime/Core/**/*.cs` 链接进去（`AssemblyName = NetSync.Core`）：

```xml
<ProjectReference Include="path/to/NetSync/Server~/NetSync.Core.csproj" />
```

或者在你的 csproj 里直接链接源码（不需要包内 csproj）：

```xml
<ItemGroup>
  <Compile Include="path/to/NetSync/Runtime/Core/**/*.cs" LinkBase="NetSync/Core" />
</ItemGroup>
```

> 包内 `Server~/NetSync.Core.csproj` 编译通过为 0 警告 0 错误；也可以把 `Runtime/Core` 里的文件复制/软链到服务端独立工程。

**服务端也用源生成器（可选，零反射）**：

```xml
<ItemGroup>
  <ProjectReference Include="path/to/NetSync/SourceGenerator~/NetSync.SourceGenerator.csproj"
                    OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
</ItemGroup>
```

业务类写成 `partial` 就会生成 `INetSyncGenerated` 实现（和 Unity 端同一套生成规则）；不加生成器时自动回退反射，行为一致。

## 2. 业务类（Unity / .NET 共享）

Unity 侧继承 `NetworkBehaviour`；纯 .NET 侧用普通类即可（可选实现 `INetLifecycle` 的 4 个回调）：

```csharp
using NetSync;

public sealed partial class PlayerNet : INetLifecycle
{
    [SyncVar(hook = nameof(OnHpChanged))]
    public int Hp = 100;

    public void OnStartServer() { }
    public void OnStartClient() { }
    public void OnStopServer() { }
    public void OnStopClient() { }

    private void OnHpChanged(int oldValue, int newValue) { }

    [Command(requiresAuthority = false)]
    public void CmdHit(int amount, NetConnection? sender = null)
    {
        Hp -= amount; // 服务器执行
    }

    [ClientRpc]
    public void RpcNotice(string text) { }
}
```

Unity 与 .NET 两端业务类的字段/RPC 集合必须一致（字段按名称序数、方法按名→参数个数→类型→Kind 编号），**共享同一份源码**最省心。

## 3. 最小服务器

```csharp
using System;
using System.Threading;
using NetSync;

var world = new NetWorld();

// 生产可改用 WebSocket（前面挂 Nginx 终止 TLS）或 KCP（UDP，低延迟）
var transport = new WebSocketNetTransport(); // 或 new TcpNetTransport() / new KcpNetTransport()
world.StartServer(transport, 28800);         // 纯 Server：无本地客户端，IsServer=true, IsClient=false

var player = new PlayerNet();                // 也可以传多个行为：new object[] { playerNet, scoreNet }
world.RegisterSceneObject(1, new object[] { player });

// 动态对象（例如房间内实体）
// var bullet = new BulletNet();
// world.SpawnDynamic("bullet", new object[] { bullet }, ownerConnectionId: 3);

var last = Environment.TickCount64;
while (true)
{
    var now = Environment.TickCount64;
    var dt = (now - last) / 1000.0;
    last = now;
    world.Tick(dt);                          // Poll 收包 + 每 50ms 同步检查
    Thread.Sleep(10);                        // 20Hz 同步只需 ~10ms 粒度
}
```

注意：
- 同一个进程只用一个活跃 `NetWorld`（`NetWorld.Active`）；`Tick` 必须在单线程里调用（所有事件、回调都在调用 `Tick` 的线程上派发）。
- 服务端发送给指定客户端：`world.SendTargetRpc(connectionId, target, nameof(Xxx), args)`；广播用 `world.SendClientRpc(target, nameof(Xxx), args)`；枚举远端连接：`world.RemoteConnections`；连接数：`world.ServerConnectionCount`（Host 含本地连接 0）。
- 连接身份：业务方法末尾的 `NetConnection` 参数能拿到 sender（`Command`）或 target（`TargetRpc`）；`NetConnection.Id` 是传输层分配的连接号，可用于连接 → 玩家的映射表。
- 纯 Server 且无远端连接时会跳过同步序列化。
- 优雅停止：`world.Stop()` 会触发所有对象的 `OnStopServer/OnStopClient` 并关闭传输。

## 4. 握手校验（.NET 服务端）

```csharp
// WebSocket：校验请求目标
var ws = new WebSocketNetTransport
{
    // target = 请求目标（路径 + 查询串），返回 null 放行，返回原因则回 HTTP 401 并断开
    HandshakePathValidator = target => target == "/?ticket=ok" ? null : "bad ticket",
};
// KCP / TCP：校验握手令牌（KCP 在 RequestConnection，TCP 在首帧）
var kcp = new KcpNetTransport
{
    HandshakeTokenValidator = token => token == "ok" ? null : "bad ticket",
};
world.StartServer(ws, 28800);
```

客户端（Unity `NetworkManager` 或对应传输）：WebSocket 写 `Path = "/?ticket=ok"`；KCP / TCP 设 `Token = "ok"`。
所有校验逻辑都在握手阶段完成，未通过校验的连接不会产生 `ClientConnected`、也不会进入 `NetWorld`。

## 5. 专用战斗服 + 大厅分房（架构模式）

NetSync 只负责「战斗同步」这一段；大厅/注册/结算请用你自己的控制通道（例如 Fantasy 的 Gate + 漫游 RPC，或 HTTP）：

```
客户端 ──大厅连接──► 大厅 ──(1) 选一个已注册战斗服，签发票据 ticket(HMAC)
   │◄── (2) mode=client, address, port, ticket
   └──(3) NetSync 直连 address:port（WebSocket ?ticket=... / KCP·TCP Token=ticket） ──► 战斗服
                                                            │ 握手验票 → 绑定对局 → Tick 跑战斗
                                                            │ 结束 → (4) 控制通道上报大厅（带票据）
                                                            ▼
                                                          大厅验票 → 幂等结算发奖 → 推客户端
```

要点：
- 战斗服启动后向大厅登记 `roomId(ip:port)` 并定时心跳（租约，超时剔除）；
- 大厅分配时 `TryReserve` 房间防止重复分配，票据有效期短（如 300 秒）+ HMAC 验签，战斗服本地验签，不回大厅查；
- 结算只信战斗服上报（`win/rounds/usedMs` + 票据），记录里带 `roomId` 的对局拒绝客户端上报；
- 参考实现见 `RollsRoyceClient/RollsRoyce/Assets/GameCommon/BattleHost/`（`BattleTicketAuth`、`BattleServerRegistrar`）与 `RollsRoyceServer/Server/Hotfix/`（`CmdStartBattle`、`Room2Game_BattleResultRequestHandler`）。
