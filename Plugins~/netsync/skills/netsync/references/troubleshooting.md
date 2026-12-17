# 排错与验证

## 1. 先看编译诊断

| 诊断 | 含义 | 处理 |
| --- | --- | --- |
| `NETSYNC001` | 使用 NetSync 特性但类没声明 `partial` | 改成 `public sealed partial class Xxx`（否则回退反射，功能可用但慢，IL2CPP 需要 link.xml 保留） |
| `NETSYNC002` | 生成器内部异常 | 把报错信息和类发给框架维护者；临时可改回非 partial 绕过 |
| `NETSYNC003` | 基类也含 NetSync 成员，跳过生成 | 把基类/子类的 NetSync 成员拆开，或接受反射回退 |

运行时 warning（`NetLog`）也要看：
- `[SyncVar] 不支持 static/const/readonly 字段` → 去掉修饰符；`readonly` 只允许 `NetList<T>`；
- `[SyncVar] 字段类型不可序列化` → 换成基元/数组/List/NetList/`[Serializable]`/`INetSerializable`；
- `[SyncVar] 找不到 hook 方法` → 检查方法名拼写与签名 `(T, T)` 或 `(object, object)`；
- `[RPC] 参数类型不可序列化` / `仅支持非泛型 void 方法` → 修签名；
- `找不到 [Command]/[ClientRpc]/[TargetRpc] 方法: X.Y` → `nameof()` 写错，或方法没有对应特性/不是实例方法；
- `[Command] 连接未就绪，已丢弃` → 在 `Update` 里等 `IsClient && IsClientReady` 再发。

## 2. 现象 → 原因 → 修复

| 现象 | 常见原因 | 修复 |
| --- | --- | --- |
| 客户端收不到 SyncVar | 客户端不是 `IsClientReady`；场景对象 netId 两端不一致/客户端场景没有对应 `NetworkIdentity`；字段是 private 且没用同一份源码 | 检查 `NetworkManager` 日志、`OnStartClient` 是否触发；`_netId` 非 0 且两端一致 |
| 改了字段客户端没变 | 在客户端改的（客户端写入不会回传）；或服务器超过一个 `SyncIntervalMs` 没 `Tick` | 只在服务器改；确认 `NetworkManager.Update` / `world.Tick` 在跑 |
| 客户端/服务器一收就报错或没跑 | SyncVar 字段集合两端不一致（版本不同/字段名不同） | 两端共用同一份业务类源码 |
| `SendCommand` 无效 | 直接调用了 `CmdXxx()` 而不是 `SendCommand(nameof(CmdXxx))`；或方法没有 `[Command]`；或参数个数/类型不匹配 | 检查特性与发送参数；重载方法不支持按名调用 |
| Command 被拒（requiresAuthority） | 对象 `OwnerConnectionId` 不是发送连接 | 场景对象用 `requiresAuthority=false` + 服务端校验，或 spawn 时传 `ownerConnectionId` |
| `SendClientRpc` warning “只能在服务器/Host 调用” | 在客户端调用了 | 服务器调，或客户端改发 Command |
| `SendTargetRpc` warning “目标连接不存在” | connId 用错（Host 本地是 0；远端用 Command 的 `sender.Id` 或连接表） | 维护 连接 id → 玩家 的映射 |
| hook 在 `StartLocal/StartHost` 里没触发 | 值没变（同步做的是字节比较，只有变化才触发） | 正常现象；初始化表现放 `OnStartClient` |
| Host 模式下客户端连接进来后状态缺失 | 连接瞬间全量状态基于当前对象字段值，后续靠 tick 差异 | 确认场景对象在 `StartHost` 前存在并已 `RegisterSceneObject` |
| 动态对象客机不出现 | `NetworkManager.RegisterPrefab` 未注册 key，或 prefab 上 `_prefabKey` 不一致 | 看 warning `未注册动态预制体 prefabKey=...` |
| WebSocket 连不上 / 立刻断 | 路径不对（服务端 `PathValidator` 返回 401）；端口被占；`wss` 直连（只支持 ws） | 看 `WebSocket 握手被拒绝` 日志；TLS 放 Nginx/LB |
| KCP 连不上 / 一直 ready=false | 服务端没监听 UDP；两端用了不同传输；`TokenValidator` 拒绝（日志 `KCP 握手被拒绝` / `KCP 握手被拒绝: <原因>`）；token 含 `|` 会被票据解析拒绝 | 确认服务端以 `KcpNetTransport` 监听同一端口（UDP）；客户端设 `Token`；看 NetLog |
| KCP 掉线 | 重传超限 dead_link（网络长时间不通） | 正常断开，业务层做重连；检查丢包/防火墙 UDP |
| TCP 立刻断开 | `TokenValidator` 拒绝（日志 `TCP 握手被拒绝`）；帧长度非法（>8MB） | 客户端设 `Token`；检查是否混用了非 NetSync 客户端 |
| WebGL 抛 `NotSupportedException` | 选用了 Tcp / Kcp，或尝试在 WebGL 做服务端 | WebGL 只能用 `WebSocket` 客户端；`WebSocketPath` 可写完整 `wss://` 地址 |
| IL2CPP 下反射回退的类失效 | link.xml 未保留业务程序集 | 都写成 `partial`，或在 `link.xml` 加 `<assembly fullname="Your.Game" preserve="all" />` |
| 场景/工程里 `NetworkManager` 二义 CS0104 | 工程里有同名类（如 Colyseus） | 写全 `NetSync.NetworkManager` |

## 3. 验证清单（改完必查）

- [ ] 编译 0 error；没有 `NETSYNC001/002/003`
- [ ] 业务类都 `partial`；字段/RPC 参数类型可序列化；hook 签名正确
- [ ] `SendCommand/SendClientRpc/SendTargetRpc` 用 `nameof(...)`；没有直接调用 RPC 方法
- [ ] 场景 `NetworkIdentity._netId` 非 0 且两端一致；`StartXxx` 在场景加载之后调用
- [ ] 纯 .NET 回环测过：Local 与 Server+Client 各跑一遍（参考 `RollsRoyceClient/Tools/NetSyncVerify`）
- [ ] Unity 里：ClientOnly 能收到初始状态与后续变更；Host 的本地表现和远端一致；专用服 `IsClient=false` 不误触发表现
- [ ] 稳态 tick 零分配（没有在 tick 里 new 数组/闭包/字符串拼接；临时数据用复用的 `NetWriter`）
- [ ] 握手校验：带合法票据能连上；无票/篡改/过期票据被拒（WebSocket 401 `WebSocket 握手被拒绝`；KCP `KCP 握手被拒绝`；TCP `TCP 握手被拒绝`）

## 4. 性能注意事项

- 稳态（无字段变化）不会分配：每行为复用 `ScratchWriter` 序列化比较字节；但**字段里有数组/List/NetList 时每次 tick 仍会逐元素序列化**，列表很大时考虑减少同步频率（调大 `world.SyncIntervalMs`）或拆到多个对象。
- 变化时才 `CopySegment`/发包；变化频繁的字段（如每帧变化的坐标）按 20Hz 默认节奏已经够用，不要每帧改。
- 接收端 `NetReader` 零拷贝切片 + 生成代码的直接读参调用，RPC 接收不带 `object[]`、不反射（前提：`partial`）。
- 纯 Server 无远端连接时直接跳过同步序列化。
- 已知可继续优化的点：变化时消息 `byte[]` 分配（接对象池）、赋值置脏标记（目前每 tick 全量序列化比字节）。
