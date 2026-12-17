# 服务端引用（纯 .NET，无 Unity 依赖）

`Runtime/Core` 不依赖 UnityEngine（netstandard2.1，C# 9），可直接复用到 .NET 服务端。

## 方式一：ProjectReference

```xml
<ProjectReference Include="path/to/NetSync/Server~/NetSync.Core.csproj" />
```

## 方式二：链接源码

```xml
<Compile Include="path/to/NetSync/Runtime/Core/**/*.cs" LinkBase="NetSync/Core" />
```

## 可选：服务端也用源生成器（零反射快速路径）

业务类写成 `partial`，服务端工程在 csproj 里加：

```xml
<ProjectReference Include="path/to/NetSync/SourceGenerator~/NetSync.SourceGenerator.csproj"
                  OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
```

生成的代码只依赖 `NetSync.*` 与 `System.*`，Unity 客户端与服务端可共享同一份业务类源码。
不加生成器时自动回退反射实现，行为一致。

## 最小服务端示例

```csharp
using NetSync;

var world = new NetWorld();
world.StartServer(new WebSocketNetTransport(), 28800); // 或 TcpNetTransport
var player = new MyPlayerNet();                        // partial class : INetLifecycle / 普通业务类
world.RegisterSceneObject(1, new object[] { player });

while (running)
{
    world.Tick(0.05); // 收包 + 20Hz SyncVar 差异下发
    Thread.Sleep(50);
}
```

注意：
- Unity 侧使用 `NetworkBehaviour`（MonoBehaviour）；纯 .NET 侧业务类可直接挂 `[SyncVar]` / `[Command]` / `[ClientRpc]` / `[TargetRpc]`，可选实现 `INetLifecycle` 接收 `OnStartServer/OnStartClient/OnStop*`；
- 场景对象/动态对象的 `netId` 两端需一致；动态对象用 `world.SpawnDynamic(prefabKey, behaviours)`；
- 两种服务端模式：
  - 专用服：`world.StartServer(transport, port)`（纯 Server，无本地客户端）；
  - 单机/Host：`world.StartHost(transport, port)` 或 `world.StartLocal()`（同进程兼客户端，可接远端）；
- 传输层可自定义：实现 `INetTransport` 接入 Fantasy / 自研网关。
