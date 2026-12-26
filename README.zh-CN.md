# Barotrauma Dev MCP

[English](README.md) | 简体中文

面向 **Barotrauma 1.15+** Mod 开发的纯 C#、零第三方依赖 [MCP (Model Context Protocol)](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports#stdio) 工具链，完整支持 **macOS / Windows / Linux** 三平台，以及 **图形客户端 (Client)** 与 **无头独立服务端 (DedicatedServer)** 双端。

外部 AI 客户端通过 stdio 启动独立常驻的 `MCPHost/BarotraumaMCPHost.dll`，由 Host 经本地回环 HTTP 与游戏内原生插件通信。即使游戏退出、崩溃或重启，同一 MCP 会话仍可继续编译 Mod、读取崩溃日志或重新拉起进程。

- **协议兼容**：MCP stdio `2025-11-25`、`2025-06-18`、`2025-03-26`、`2024-11-05`
- **双端隔离**：图形客户端默认 `127.0.0.1:27095`，无头服务端默认 `127.0.0.1:27096`，同一会话通过 `target: "client" | "server"` 切换
- **全平台产物**：根目录 `MCPHost/` 跨平台通用（.NET 8，支持向前滚动到更高主版本运行时）；插件按 `bin/{Mac,Windows,Linux}/{Client,Server}/` 布局，已在 `PluginInfo.xml` 完整注册

---

## 快速开始（macOS / Windows / Linux）

### 1. 放置模组并启用

将本仓库放到 Barotrauma 游戏根目录的 `LocalMods/BarotraumaMCP`：

| 平台 | 默认游戏根目录（`<GameDir>`） |
| --- | --- |
| **macOS** | `~/Library/Application Support/Steam/steamapps/common/Barotrauma/Barotrauma.app/Contents/MacOS` |
| **Windows** | `C:\Program Files (x86)\Steam\steamapps\common\Barotrauma` |
| **Linux** | `~/.local/share/Steam/steamapps/common/Barotrauma` |

启用步骤：
1. 确保本机已安装 **.NET 8 及以上运行时或 SDK**（`dotnet --info` 可用）。
2. 启动 Barotrauma，在主菜单 **模组 (Mods)** 中勾选 **BarotraumaMCP** 并应用。
3. 已启用的原生 C# 插件可以直接在 Agent 内确认。首次在游戏菜单启用模组并立即应用时，也可以使用游戏原生确认框。

#### 在 Agent 内授权已有 DLL

更新 MCPHost 后，重新连接 `barotrauma` 服务。确认工具列表中有 `approve_dlls`，并通过 `game_status` 检查 `buildApprovalForm: true`。该字段只表示连接支持表单。请使用需要人工确认的客户端模式。T3 Code 的 Full Access 可能自动批准表单，Host 无法区分自动批准与手动点击。

1. 调用 `approve_dlls {"action":"check"}` 只读检查。Host 按 `config_player.xml` 的启用清单核对当前平台的 Client 和 Server DLL，包括主程序集和额外程序集。外部编译、版本库拉取、复制和创意工坊更新都无需重新构建。
2. 调用 `approve_dlls {"action":"request"}`，在一张表单中核对新增、移动和变更文件的完整路径与 SHA-256。确认仅适用于列出的版本。缺失文件、越界路径和符号链接不能授权。带 `assemblies.sig` 的包列在 `nativeVerification` 中，由游戏验证签名。
3. `Approved` 表示已合并到 `Data/approvedassemblies.xml`。游戏正在运行或仍有已确认的构建等待应用时，返回 `PendingColdLaunch`。若游戏正在运行，先正常 `stop_game`，再用 `launch_game` 冷启动客户端。Host 会重读清单并复核哈希。完成后用 `check` 复查，`UpToDate` 表示已全部匹配。

也可直接用 `launch_game` 冷启动客户端。支持表单时，Host 在启动前应用已确认的构建，遇到其余待授权 DLL 会先在会话内询问。拒绝、取消或两分钟超时会中止这次启动。专服不触发此检查。直接从 Steam 启动或连接不支持表单时，仍使用游戏原生确认。

#### 通过 Host 构建时授权

调用 `build_mod` 时，当本机 SDK 编译的 DLL 与模组清单中当前平台的部署文件吻合且内容发生变化，Host 会在会话里列出项目、DLL 路径和 SHA-256。你可以选择：

- **仅信任本次构建**（T3 中的 `Approve`，返回 `once`）。下次 DLL 内容变化时重新询问。
- **信任此项目后续构建的下列 DLL**（返回 `always`）。同一构建项目再次产出这些 DLL 时自动续批。新增 DLL 路径或改用另一个构建项目时重新询问。
- **拒绝或取消**。Host 不登记这次授权。两分钟内没有回应也按取消处理。

构建授权在下次通过 `launch_game` 冷启动客户端时复核并应用。`reload_mod` 的客户端构建走同一确认流程，允许 `fallback_restart: true` 时可以冷启应用已确认的构建。

Host 在本机游戏目录的 `Data/barotraumamcp-build-trust.xml` 保存项目授权和等待冷启动的哈希。关闭 Host 后移除对应的 `Assembly` 条目即可撤销后续自动续批。`Deployed` 只记录待应用的已部署文件路径和 SHA-256，不授予续批权限。游戏已经批准的具体版本由游戏自己的信任记录管理。

### 2. 配置 AI 客户端（MCP）

Host 入口位于 `<ModDir>/MCPHost/BarotraumaMCPHost.dll`。不同平台只需传入 `dotnet` 路径与该 DLL 的绝对路径（路径含空格时保留引号，无需写死特定个人目录）。

**macOS / Linux（在模组根目录执行）：**

```sh
host="$PWD/MCPHost/BarotraumaMCPHost.dll"
sdk="$(command -v dotnet)"

# Codex CLI
codex mcp add barotrauma -- "$sdk" "$host"

# Claude Code
claude mcp add --transport stdio barotrauma -- "$sdk" "$host"
```

**Windows（PowerShell，在模组根目录执行）：**

```powershell
$hostDll = (Resolve-Path ".\MCPHost\BarotraumaMCPHost.dll").Path
$dotnet = (Get-Command dotnet).Source

# Codex CLI
codex mcp add barotrauma -- $dotnet $hostDll

# Claude Code
claude mcp add --transport stdio barotrauma -- $dotnet $hostDll
```

**通用 MCP JSON 配置（Cursor / Windsurf / 其他 MCP 客户端）：**

```json
{
  "mcpServers": {
    "barotrauma": {
      "command": "dotnet",
      "args": [
        "<GameDir>/LocalMods/BarotraumaMCP/MCPHost/BarotraumaMCPHost.dll"
      ],
      "env": {
        "BAROTRAUMA_GAME_DIR": "<GameDir>"
      }
    }
  }
}
```

> 在 **T3 Code** 中，可直接让助手调用 `t3_mcp_server_update` 为全局或当前项目注册名为 `barotrauma` 的 stdio 服务，将 `dotnet` 绝对路径填入 `command`、将 `BarotraumaMCPHost.dll` 绝对路径放入 `args` 数组即可。

连接完成后调用 `game_status` 验证状态；也可以直接请求 `curl -fsS http://127.0.0.1:27095/health`（客户端）或 `http://127.0.0.1:27096/health`（服务端）。内部回环 HTTP 接口拒绝携带 `Origin`、缺失 `Host` 或非本机 `Host` 的请求。

### 3. 安装配套 Skill（推荐）

本仓库内置了通用配套技能 [`.agents/skills/barotrauma-mcp/SKILL.md`](.agents/skills/barotrauma-mcp/SKILL.md)，涵盖双端路由边界、远程冷启动授权流、多人联机模组顺序对齐与大厅复核、卸载泄漏定位及热点剖析规范。

在本仓库内打开支持 `.agents/skills/` 的 AI 工具时会自动发现；若希望在开发**其他 Mod 仓库**时也能自动调用该技能，请将其链接或复制到对应客户端的全局技能目录：

**macOS / Linux（在模组根目录执行，按所用客户端任选其一或多个）：**

```sh
skill="$PWD/.agents/skills/barotrauma-mcp"

# Codex CLI / 通用 .agents
mkdir -p ~/.agents/skills && ln -sfn "$skill" ~/.agents/skills/barotrauma-mcp

# Claude Code
mkdir -p ~/.claude/skills && ln -sfn "$skill" ~/.claude/skills/barotrauma-mcp

# Antigravity / Gemini
mkdir -p ~/.gemini/config/skills && ln -sfn "$skill" ~/.gemini/config/skills/barotrauma-mcp
```

**Windows（PowerShell，在模组根目录执行，按所用客户端任选其一或多个）：**

```powershell
$skill = (Resolve-Path ".\.agents\skills\barotrauma-mcp").Path

# Codex CLI / 通用 .agents
New-Item -ItemType Directory -Force "$env:USERPROFILE\.agents\skills" | Out-Null
Copy-Item -Recurse -Force $skill "$env:USERPROFILE\.agents\skills\barotrauma-mcp"

# Claude Code
New-Item -ItemType Directory -Force "$env:USERPROFILE\.claude\skills" | Out-Null
Copy-Item -Recurse -Force $skill "$env:USERPROFILE\.claude\skills\barotrauma-mcp"

# Antigravity / Gemini
New-Item -ItemType Directory -Force "$env:USERPROFILE\.gemini\config\skills" | Out-Null
Copy-Item -Recurse -Force $skill "$env:USERPROFILE\.gemini\config\skills\barotrauma-mcp"
```

---

## 环境变量

| 环境变量 | 作用端 | 默认行为 |
| --- | --- | --- |
| `BAROTRAUMA_GAME_DIR` | Host | 自动从 `MCPHost/` 或当前工作目录向上查找包含 `Barotrauma.dll` 与 `LocalMods/` 的游戏根目录 |
| `BAROTRAUMA_MCP_URL` | Host | `http://127.0.0.1:27095`（图形客户端地址） |
| `BAROTRAUMA_MCP_SERVER_URL` | Host | `http://127.0.0.1:27096`（无头服务端地址） |
| `BAROTRAUMA_MCP_PORT` | Client 插件 | 监听 `127.0.0.1:27095`（修改端口后需同步设置 `BAROTRAUMA_MCP_URL`） |
| `BAROTRAUMA_MCP_SERVER_PORT` | Server 插件 | 监听 `127.0.0.1:27096`（修改端口后需同步设置 `BAROTRAUMA_MCP_SERVER_URL`） |

---

## 构建与多平台部署

工程结构对齐标准 Barotrauma 多平台插件布局（`ClientProject` / `ServerProject` / `SharedProject` / `Solutions`）。

### 单平台构建

```sh
# macOS
dotnet build Source/Solutions/OSXSolution.slnf -p:NuGetAudit=false --disable-build-servers -m:1

# Windows
dotnet build Source/Solutions/WindowsSolution.slnf -p:NuGetAudit=false --disable-build-servers -m:1

# Linux
dotnet build Source/Solutions/LinuxSolution.slnf -p:NuGetAudit=false --disable-build-servers -m:1
```

### 全平台六目标交叉构建

项目通过 NuGet 自动拉取 `Barotrauma.ReferenceAssemblies.Vanilla.Publicized`、`Barotrauma.ReferenceAssemblies.Libraries`、`HarmonyX` 与 `System.Collections.Immutable`（均为编译期 `PrivateAssets="all"`，不带入运行期依赖），无需手工准备 `-p:Refs`，直接执行即可一次性构建并部署全部 6 组插件与 `MCPHost/`：

```sh
dotnet build Source/BarotraumaMCP.sln -p:NuGetAudit=false --disable-build-servers -m:1
```

### 目录结构

| 目录 / 文件 | 说明 |
| --- | --- |
| `PluginInfo.xml` | 原生插件清单，声明 Mac / Windows / Linux × Client / Server 共 6 个入口（`notsyncedinmultiplayer="true"`） |
| `.agents/skills/barotrauma-mcp/` | 配套 AI Agent 技能（`SKILL.md`），提供双端路由、联机模组顺序校验与专项排错流程 |
| `MCPHost/` | 自动部署的跨平台 stdio Host（`BarotraumaMCPHost.dll`、`.deps.json`、`.runtimeconfig.json`） |
| `bin/{Mac,Windows,Linux}/{Client,Server}/` | 各平台自动部署的原生插件产物（仅 `.dll` + `.deps.json`） |
| `Source/ClientProject/` | 客户端工程（`MacClient` / `WindowsClient` / `LinuxClient`）与图形/输入/UI 源码 |
| `Source/ServerProject/` | 服务端工程（`MacServer` / `WindowsServer` / `LinuxServer`）与 DedicatedServer 回合源码 |
| `Source/SharedProject/` | 双端共享插件逻辑（HTTP 桥接、日志、检查、场景操控、暂停、遥测）及与 Host 共用的工具目录/参数/路径/JSON（`Catalog.cs`、`Arguments.cs`、`Paths.cs`、`WireJson.cs`） |
| `Source/HostProject/` | 跨平台 stdio Host（`GameHost.cs`、`LocalGame.cs`、`Program.cs`） |
| `Source/Solutions/` | `OSXSolution.slnf`、`WindowsSolution.slnf`、`LinuxSolution.slnf` |
| `Source/Tests/` | `Smoke` 自动化集成测试与无头实机验证 |
| `Source/obj/` | 集中构建中间产物（已纳入 `.gitignore`） |

---

## 双端路由说明

36 个工具中，33 个可通过 `target: "client" | "server"` 选择目标，默认 `"client"`。`build_mod` 和 `approve_dlls` 在 Host 本地执行，`diff_entity` 同时读取两端，这三个工具均不接受 `target`。

- `target: "client"`：操作本地图形客户端（MCP 端口 `27095`）。
- `target: "server"`：操作本地无头 `DedicatedServer`（端口 `27096`）。服务端 `mainMenu: true` 表示位于联机大厅；调用仅限图形客户端的 3 个工具（`capture_screenshot`、`inspect_ui`、`interact_ui`）会直接返回 `409`。
- `spawn_item` 保留了原有的 `target: "player_hand" | "player_inventory" | "world"` 兼容写法；当需要用 `target` 指定 `"client" | "server"` 路由时，使用 `placement` 或 `containerEntityId` 指定物品落点。

---

## 工具一览（共 36 个）

### 进程、构建与热重载

| 工具 | 说明 |
| --- | --- |
| `game_status` | 查询目标进程 PID、插件在线状态、当前画面、回合状态和待读日志数。`health` 带有 `isMultiplayer`、`connecting`、`connected`、`localCharacterId` 和 `clientCount`。客户端完成原生握手后 `connected` 为真，专服实例就绪时该值为真，专服的本地角色 ID 恒为 `null`。插件离线时返回审批诊断（`Disabled`/`New`/`Moved`/`Modified`/`Approved`） |
| `launch_game` | 跨平台启动本地图形客户端或 `DedicatedServer`。`wait_ready_seconds` 默认 `0`，最长等待 `60` 秒 |
| `approve_dlls` | `action: "check"` 只读核对已启用 DLL，`action: "request"` 通过 MCP 表单确认当前版本。无需编译或启动游戏 |
| `stop_game` | 向选定进程发送正常退出请求（在线服务端走原生 `quit`，macOS 走 AppKit、Windows 走 `CloseMainWindow`、Linux 走 `SIGTERM`），最多等待 20 秒确认退出 |
| `read_crash_logs` | 读取最新的客户端 `crashreport*.log` 或服务端 `servercrashreport*.log`（按修改时间倒序）。`limit` 默认 `3`，`max_chars` 默认 `12000` |
| `build_mod` | 省略 `project` 时自动查找 `LocalMods/<mod>` 内唯一的 `.csproj`。显式 `project` 接受 Mod 内的 `.csproj`、`.sln` 或 `.slnf` 相对路径，拒绝越界和符号链接。`configuration` 支持 `Debug`/`Release`，限时 120 秒 |
| `reload_mod` | 在客户端主菜单或服务端大厅完成 `卸载 → 校验 GC 回收 → 构建 → 重载初始化`；`build` 默认 `true`，`end_round_first` 与 `fallback_restart` 默认 `false` |
| `plugin_unload` | 在主菜单/大厅卸载指定已启用原生插件并在两次阻塞压缩全代 GC 间等待终结器以校验 `AssemblyLoadContext` 回收（禁止卸载 `BarotraumaMCP` 自身）；若仍未回收则返回 503 并附带本次 ALC 的保留源诊断 |
| `plugin_load` | 在主菜单/大厅加载并完成指定已启用原生插件初始化，附带本次控制台诊断日志 |

### 诊断、检查与属性调试

| 工具 | 说明 |
| --- | --- |
| `get_console_logs` | 保留最近 512 条全量日志，另存最近 256 条警告和错误。`level` 可选 `all`、`warning`、`error`，`query` 按非空子串匹配文本，忽略大小写。`limit` 默认 100。用返回的 `seq` 作下一页 `since`，`more` 表示仍有匹配项，`truncated` 表示该级别在游标之后已有日志被淘汰 |
| `list_mods` | 列出已启用内容包加载顺序、路径、核心标记，已加载原生 C# 插件及可卸载状态，以及当前仍存活的残留卸载上下文 `unloadingContexts` |
| `diagnose_unload` | 扫描残留卸载上下文（`unloading`）或指定已加载插件（`loaded`）的常见强引用保留源：Harmony 补丁、原生 `PluginLoader`/`PluginData` 钩子、`DebugConsole.Commands`、游戏核心静态字段/事件、`AppDomain`/`TimerQueue` 与 `System.Text.Json` 反射缓存。支持 `mod`（按包名/目录名/程序集名匹配）与 `force_gc`（默认 `true`），扫描本身不保留强引用 |
| `list_harmony_patches` | 按 `query`（方法签名或 Owner）查询 Harmony 补丁，逐条返回 `kind`/`owner`/`priority`/`before`/`after`；传 `conflicts_only: true` 仅筛选 ≥2 个不同 Owner 的冲突方法 |
| `inspect_prefab` | 按 `identifier` 查询 `item`、`character`、`affliction`、`talent`、`structure`、`job`、`submarine` 或 `event`，精确匹配优先。潜艇按名称检索。`overrides` 按生效优先级列出声明的包和路径，单一声明返回空数组。`include_xml: true` 附加最多 4000 字符的 `xml` 和 `xmlTruncated`，潜艇的 `xml` 为 `null` |
| `inspect_entity` | 按 `id` 或 `query` 查询实体。`detail` 默认 `summary`，保留原有字段。`full` 在 `details` 中补充角色生命体征、按强度降序的伤病、手持物、背包和穿戴槽（最多 64 项）及 AI 目标，或物品接线板端口、接收端和最近信号（未收发为 `null`），或舱室火源位置与大小（最多 16 个）、开口数与致命压力 |
| `diff_entity` | 并发比对两端的物品、角色或舱室。支持按 `id` 或 1–20 个 `ids`（范围 0–65535）精确比对，也可省略 ID 按 `scope`（`all`/`characters`/`items`/`hulls`，默认 `all`）与 `limit`（1–100，默认 20）全图扫描，仅返回不同步项并按单端缺失、差异字段数、坐标偏差和 ID 排序。`position_tolerance` 默认 5（0–1000），其余数值绝对容差 0.001 |
| `set_component_field` | 修改回合中实体的公共实例字段或属性（支持 `bool`/`int`/`float`/`string` 及 `{"x":10,"y":5}`），返回旧值与读回值 |
| `run_console_command` | 在选定进程执行原生控制台命令并返回即时日志增量 |

### 回合控制与测试现场闭环

| 工具 | 说明 |
| --- | --- |
| `multiplayer` | 客户端从主菜单用 `action: "connect"` 直连。可传 `endpoint`（默认 `127.0.0.1:27015`，省略端口取 27015）、昵称 `name`、服务器密码 `password` 和 `wait_connected_seconds`（0–30，默认 0 立即返回）。`disconnect` 退出联机并回主菜单。`clients` 在任一联机端列出玩家 ID、昵称、角色、队伍、ping、是否入局、房主和权限，客户端另有 `isLocal` |
| `start_sub_test` | `submarine` 默认 `Dugong`，也可用 `sub_path` 直接从磁盘加载游戏目录或临时目录内的 `.sub` 文件（与 `submarine` 互斥，自动校验 `.sub` 后缀且拒绝越界和符号链接）。按名称加载时可传 `refresh: true` 绕过内存缓存重新读盘；回合内重测可传 `end_round_first: true` 自动先结束当前回合（无效或损坏文件会先拦截，不误结束当前回合）。客户端 `mode` 默认 `test`，也可用 `sandbox`；专服默认 `sandbox`，`mission` 需大厅启用可用的合作任务类型。非空 `level_seed` 指定关卡种子 |
| `end_round` | 客户端退回主菜单（战役仅在友好前哨站走原版保存退出），服务端执行原生 `EndGame` 回到大厅 |
| `spawn_item` | 按世界坐标、`containerEntityId` 或角色 `placement` 刷出物品。角色落点支持 `player_hand`、`player_inventory`、`world` 和五个穿戴槽 `head`、`inner_clothes`、`outer_clothes`、`card`、`bag`。专服或指定 NPC 可传 `characterId`。穿戴需要兼容空槽，失败会清理临时物品并返回 409。支持 `condition`（0–100%）与 `quality`（0–3） |
| `spawn_character` | 按 `species` 与绝对坐标 `x/y`，或相对角色（默认当前玩家，服务端或指定 NPC 可传 `characterId`）偏移 `offset_x/offset_y`（默认 `150/0`）刷出角色，可选 `team`（`None`/`FriendlyNPC`/`Team1`） |
| `set_character_state` | 修改角色状态（服务端需传 `characterId`，客户端默认当前玩家）：可组合 `heal_all: true`、`afflictions: [{"identifier":"burn","strength":12}]`、跨舱世界坐标 `teleport: {"x":10,"y":5}` |
| `set_hull_state` | 单人或专服回合内用 `hullId` 或 `characterId` 定位舱室，二选一。客户端可省略定位，使用受控角色当前舱室。至少传一项变更，可组合 `water_percent`、`oxygen_percent`（0–100）、`fire`（`ignite` 或 `extinguish`）和 `breach: true`。仅点火时可传 `fire_size`（宽度 10–200，默认 50）。破口会损毁一段关联墙体；无可破损墙段返回 409。返回水氧百分比、火源数、开启的 Gap 数和破损墙体 ID |
| `cleanup_entities` | 在同一回合内快速复位现场：可组合 `ids: [...]` 删除实体、`remove_dead: true` 清理死亡 NPC、`repair_submarine: true` 修复主潜艇墙体与设备，排水、灭火并恢复满氧 |

### 精确帧步进、测试输入与战斗/性能遥测

| 工具 | 说明 |
| --- | --- |
| `pause_game` | `paused: true` 冻结世界更新（检查、渲染、截屏继续运行），`false` 恢复 |
| `step_frames` | 暂停状态下精确推进 `1–60` 个原生 60 Hz 固定步，返回步数与最新 `roundTime`。空专服可传 `accelerated: true` 跳过固定步之间的等待 |
| `control_character` | `aim` 以坐标或 `targetEntityId` 瞄准，`shoot` 按时长或 `shots` 射击，`reload` 装弹。`select_slot` 装备快捷栏 0–9、右手 10 或左手 11。`move` 需要 `direction`（left/right/up/down），可传 `run`、`crouch`，默认 500 ms。`use` 可传 `mode`（use/select/deselect）、`targetEntityId`，默认 200 ms。时长 `duration_ms` 为 16–5000。`drop` 按 `slot` 或 `itemId` 丢弃，省略时丢第一件手持物品。`clear` 释放输入并恢复接管前启用的 AI。联机客户端仅能操作本机玩家，专服用 `characterId` 指定角色 |
| `get_perf_stats` | 读取最近/最长 Update 耗时、物品/角色/舱室数、托管内存及各代 GC 计数。客户端另有 FPS 与粒子数。联机时 `network` 返回在线人数，客户端还有原生 ping（毫秒，暂无样本时为 `null`）及服务端最近确认收到的客户端实体事件 ID，专服还有缓冲的实体事件数。单机时 `network` 为 `null` |
| `network_metrics` | 回合内按需 `start`/`read`/`stop`（可选 `reset`、`limit` 1–50 默认 20）采样联机网络：实体事件创建/发送/接收计数与 Top 排行、专服事件队列与各客户端未确认事件峰值、客户端 ACK 增量与 ping，以及实际收发字节/包数与可靠通道重传统计。停止、回合结束或断连自动撤销采样补丁 |
| `profile_runtime` | 回合内按需 `start`/`read`/`stop`（`start` 可选 `owner` 子串过滤、`include_phases` 默认 `true`、`max_methods` 1–64 默认 32；`limit` 1–50 默认 20；可选 `reset`）剖析整帧 Update、7 个核心主循环阶段及被补丁方法的调用次数、总/均/最大/P95（近 128 次）耗时、精确托管分配字节增量与 GC 增量（客户端另报 FPS）。热路径零分配，停止或回合结束自动清理专用补丁 |
| `combat_metrics` | `start` / `read` / `stop`（可选 `reset: true`）采样发射弹丸数、角色与结构命中伤害、最近 50 条事件与伤病增量、窗口 FPS、最长 Update 及 GC 增量 |

### 图形 UI 与原生截屏（仅客户端）

| 工具 | 说明 |
| --- | --- |
| `capture_screenshot` | 在 Draw 末尾输出 PNG。可按 `crop`（x/y/width/height）裁剪，按 `nodeId` 裁剪实时像素框（`padding` 0–200，默认 8），或按 `entityId` 聚焦一帧（可选 `zoom` 0.25–4，随后恢复相机）。三种模式互斥。`max_side` 为 1–2560，默认 1280。`save_path` 可在本模组或系统临时目录新建 PNG |
| `inspect_ui` | 返回屏幕、弹窗和 HUD 控件的 `nodeId`、像素框、文本、`overflowsParent` 与 `actions`。按控件能力提供 `toolTip`、滚动进度 `value`、选项摘要 `options`（最多 32 项，含当前选中索引）。支持 `query`、`max_depth`、`max_nodes` 和 `only_visible` |
| `interact_ui` | 按 `nodeId` 或唯一匹配的 `query` 定位。`click` 激活按钮、勾选框或列表项。`set_text` 写入 `text`（空串清空，密码回显脱敏），可选 `submit`。`select` 用从 0 起的 `index` 或完整 `option` 标签选择列表或下拉选项。`scroll` 用 `value`（0–1）设置进度。查询有歧义或截断时返回候选和错误标记 |

---

## 典型开发工作流

### 1. 无头服务端零弹窗闭环（推荐用于日常改逻辑/数值）

启用 BarotraumaMCP 后，专服在没有客户端连接时不会触发“全员倒下”的 120 秒结束回合倒计时。有人连接后沿用原版判定。空服仍可用 `end_round` 返回大厅，或用 `stop_game` 停服。

1. 启动服务端并确认在线：`launch_game {"target":"server","wait_ready_seconds":60}` → `game_status {"target":"server"}`
2. 开启测试潜艇：`start_sub_test {"target":"server","submarine":"Dugong"}`（轮询至 `inRound: true`）
3. 布置与复测现场：
   - 刷容器并往内部装入配件/弹药：`spawn_item {"target":"server","identifier":"toolbox","x":0,"y":0}` → `spawn_item {"target":"server","identifier":"batterycell","containerEntityId":123}`
   - 调整角色伤病/位置：`set_character_state {"target":"server","characterId":456,"afflictions":[{"identifier":"burn","strength":20}]}`
   - 单回合连续复位：`cleanup_entities {"target":"server","remove_dead":true,"repair_submarine":true}`
4. 改完目标 Mod 代码后返回大厅热重载：`end_round {"target":"server"}` → `reload_mod {"target":"server","mod":"YourMod","project":"Source/ServerProject/MacServer.csproj"}`
5. 测试结束干净停服：`stop_game {"target":"server"}`

### 2. 图形客户端自动射击、逐帧截屏与 UI 验收

1. 在单人 `Dugong` 回合为玩家装备武器并刷好弹药与目标（将下方 `123` 换为实际目标实体 ID）。
2. `control_character {"action":"reload"}` → `pause_game {"paused":true}` → `combat_metrics {"action":"start","reset":true}`。
3. 循环调用 `control_character {"action":"shoot","targetEntityId":123,"shots":1}`、`step_frames {"frames":1}`、`capture_screenshot {}`，再通过 `combat_metrics {"action":"read"}` 核对每发弹丸命中、伤势增量与剩余血量。
4. 结束后释放状态：`control_character {"action":"clear"}`、`combat_metrics {"action":"stop"}`、`pause_game {"paused":false}`。
5. 用 `inspect_ui {"query":"GUIButton"}` 找出支持 `click` 的节点，可先用 `capture_screenshot {"nodeId":12}` 查看局部，再调用 `interact_ui {"action":"click","nodeId":12}`。

### 3. 本地客户端与专服同步比对

1. 依次调用 `launch_game {"target":"server","wait_ready_seconds":60}` 和 `launch_game {"wait_ready_seconds":60}`。
2. 从客户端主菜单调用 `multiplayer {"action":"connect","name":"Tester","wait_connected_seconds":30}`。专服启用密码时，一并传入 `password`。用 `multiplayer {"target":"server","action":"clients"}` 核对名单。
3. 客户端就绪后调用 `start_sub_test {"target":"server","submarine":"Dugong"}`。两端的 `game_status` 都显示 `inRound: true` 后，通过 `inspect_entity {"target":"server","query":"toolbox","limit":1}` 取得实际物品 ID。
4. 可直接调用 `diff_entity {"scope":"all","limit":20,"position_tolerance":5}` 扫描全图不同步实体，或按单个 ID（如 `{"id":123}`）精查。移动实体的双端采样可能跨帧，可在静止后复查。联机流量和事件积压可用 `network_metrics {"target":"server","action":"start"}` → `read` → `stop` 采样。
5. 调用 `multiplayer {"action":"disconnect"}` 让客户端回主菜单，再用 `end_round {"target":"server"}` 结束专服回合。

### 4. 插件卸载泄漏定位与热点剖析

1. 卸载失败或控制台提示插件未完全卸载时，调用 `list_mods {}` 查看 `unloadingContexts`，再调用 `diagnose_unload {"mod":"YourMod"}` 直接读取残留的 Harmony 补丁、原生钩子、控制台命令、游戏核心静态引用、Timer 与 JSON 缓存路径（也可在卸载前对已加载插件做预检）。
2. 回合内排查卡顿或高分配时，调用 `profile_runtime {"target":"server","action":"start","owner":"YourMod"}` → 执行若干帧或操作 → `profile_runtime {"target":"server","action":"read"}` 查看阶段耗时占比、方法总/均/最大/P95 耗时和精确托管分配增量，最后 `stop` 释放临时补丁。

---

## 自动化测试（Smoke）

```sh
# 完整 Smoke 套件（含协议、Client/Server 双轮原生 ALC 卸载回收、6 平台路径与审批诊断、以及本机无头 DedicatedServer 实机验收）
dotnet run --project Source/Tests/Smoke.csproj --no-build

# 仅复跑本机无头 DedicatedServer 实机测试
dotnet run --project Source/Tests/Smoke.csproj --no-build -- --dedicated
```

- Smoke 在临时隔离目录内运行，自动使用独立端口与配置，绝不改动玩家存档或 `config_player.xml`，测试结束自动清理临时目录并确认无残留进程。
- Apple Silicon 上加载游戏自带 x64 运行时需要 Rosetta 与 x64 `dotnet`。
