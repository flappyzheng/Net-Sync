# NetSync AI Skills

给 AI 编码助手用的 NetSync 技能包，让任意 Agent 装上后能直接安装、开发、排错，不用手写样板代码。适用于任何支持 `SKILL.md`（Agent Skills）的工具：Claude Code、Codex、Cursor、GitHub Copilot 等。

技能内容按「**Agent 高效开发 + 人也能一眼看懂**」组织：先讲 6 条思维模型，再给开发流程、API 速查、常见写法和排错表；复杂细节放在 `references/` 里按需查阅。

## 包含的 Skill

| Skill | 作用 |
| --- | --- |
| `netsync` | NetSync 完整知识：安装接入（Unity UPM / 纯 .NET 服务端）、`[SyncVar]` / `[Command]` / `[ClientRpc]` / `[TargetRpc]` / `[Server]` / `[Client]`、`NetList<T>`、`NetWorld` 四种模式（Local / Host / ServerOnly / ClientOnly）、WebSocket/TCP/KCP 传输（WebSocket 支持 WebGL）、Roslyn 源生成器、握手校验（票据/令牌直连）、性能与排错 |

## 方式一：让 AI 自动安装（推荐）

把下面这句话原样发给任意 AI 助手：

> 按照 https://github.com/flappyzheng/Net-Sync/blob/main/Plugins~/netsync/README.md 里的说明，帮我安装 NetSync 的 AI skill。

AI 会自行：拉取 `Plugins~/netsync/skills/netsync/`（`SKILL.md` + `references/`）→ 先问你是装到项目级还是用户级 → 删除同名旧版本 → 复制到对应 skills 目录 → 告诉你安装路径和是否需要重启。装好后不需要手动调用 skill，直接提 NetSync 就会自动触发。

## 方式二：手动安装

下载仓库 ZIP（Code → Download ZIP）解压，或 sparse checkout 只拿技能目录：

```bash
git clone --depth 1 --filter=blob:none --sparse https://github.com/flappyzheng/Net-Sync.git
cd Net-Sync
git sparse-checkout set "Plugins~/netsync/skills"
```

把 `Plugins~/netsync/skills/netsync`（整个文件夹）复制到你的工具 skills 目录：

| 工具 | 项目级 | 用户级（所有项目） |
| --- | --- | --- |
| Claude Code | `<项目>/.claude/skills/` | `~/.claude/skills/` |
| Codex | — | `~/.codex/skills/` |
| Cursor | `<项目>/.cursor/skills/` | 同时读取 `~/.claude/skills/`、`~/.codex/skills/` |
| GitHub Copilot | `<项目>/.github/skills/` | `~/.copilot/skills/` |

安装后目录应为 `skills/netsync/SKILL.md` 和 `skills/netsync/references/*.md`。重启工具生效。

## 更新

重新拉取/下载本仓库 → 删除旧的 `netsync` 文件夹 → 复制新的进去 → 重启工具。

## 装好后怎么用（直接说需求）

- “用 NetSync 帮我做一个房间：玩家列表和血量用 SyncVar 同步，开火走 Command，受击飘字走 ClientRpc。”
- “把 NetSync 接到我现有的 Unity 项目里，单机和联机共用一套 `NetworkBehaviour`。”
- “我想把战斗逻辑放到纯 .NET 服务端，和 Unity 客户端共用同一份代码，怎么接？”
- “大厅分房给一个战斗服地址 + 票据，客户端直连战斗服，帮我按 NetSync 握手校验实现。”
- “客户端收不到 SyncVar 变化 / Command 没触发 / 编译报 NETSYNC001，帮我排查。”

技能会按 `SKILL.md` 的「开发流程」推进：先定权威与模式 → 写 `partial` 业务类 → 接入场景/启动 → 用回环测试验证 → 给 Unity 验证与排错清单。

## 本仓库里的 NetSync 本体

- 包名 `com.netsync.framework`，命名空间 `NetSync`，UPM 安装：`https://github.com/flappyzheng/Net-Sync.git`（可跟 `#v1.0.2` 锁版本）；
- 纯 .NET 服务端引用 `Server~/NetSync.Core.csproj`；
- 使用文档见仓库根目录 `README.md`。
