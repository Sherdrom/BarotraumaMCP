---
name: barotrauma-mcp
description: >-
  Use this skill before every BarotraumaMCP tool call to check DLL approvals. It covers
  Barotrauma 1.15+ mod development, testing, debugging, and profiling through the server,
  including client and dedicated-server workflows, multiplayer
  connection and mod-order verification, desync checks, UI automation, plugin unload leak
  diagnostics, and runtime profiling.
---

# BarotraumaMCP 配套工作流指南

本技能用于指导通过 `barotrauma` MCP 服务（36 个工具，支持 Client 与 DedicatedServer 双端）高效完成 Barotrauma 1.15+ 模组开发、联机测试与疑难诊断。

## 0. 每次调用前检查 DLL 授权

每次调用 `barotrauma` 工具前都先运行下方只读检查，包括 `game_status`、专服、连续调用和重试。使用 MCPHost 实际的游戏目录（优先看 `BAROTRAUMA_GAME_DIR`），不沿用上次结果。

- Windows 使用 [PowerShell 脚本](scripts/check_dll_approval.ps1)，运行 `powershell.exe -NoProfile -File "<本技能目录>\scripts\check_dll_approval.ps1" -GameDir "<游戏目录>"`。也可以使用 `pwsh`。
- macOS 和 Linux 使用 [Bash 脚本](scripts/check_dll_approval.sh)，运行 `bash "<本技能目录>/scripts/check_dll_approval.sh" "<游戏目录>"`。需要 `xmllint` 和平台自带的 `md5` 或 `md5sum`。

- 两个脚本都按 `config_player.xml` 的启用清单读取当前平台的 Client 和 Server DLL，逐个核对 `Data/approvedassemblies.xml` 中的完整路径和 MD5。脚本不可用时手动做同样的只读核对。构建、部署、热重载或用户确认后立即复查。
- 检查返回非零退出码时，列出新增、移动、变更、缺失或无法核实的 DLL 和原因。暂停依赖该授权的客户端加载和测试，保留必要的诊断、收尾及授权操作。专服也要检查并说明结果，客户端授权记录不能证明专服已加载插件。
- 已启用 DLL 新增、移动或变更时，优先在 Agent 会话内用 `approve_dlls {"action":"request"}` 请求用户确认。适用于外部构建、Git 更新、复制、创意工坊更新和 MCP 自身插件，无需重编译或打开游戏窗口。仅限当次列出的路径与版本。缺失、越界、签名需原生验证或无法核实的文件另行报告。
- 只接受用户亲自操作的 MCP 表单或游戏原生确认。拒绝、取消或超时后停止相关加载，不自动重复申请。不得代点、手写信任记录或绕过确认。`online: true`、`buildApprovalForm: true` 和构建成功都不能证明当前 DLL 已获授权。
- 若客户端会自动批准表单，先切换到需要人工审批的连接。切换前仅使用只读检查和不会触发授权的操作，避免请求授权、构建以及存在未授权 DLL 时的客户端冷启动。

## 1. 双端路由与环境选择

- **路由规则**：除 `build_mod`、`approve_dlls` 与 `diff_entity` 外，其余 33 个工具均支持 `target: "client" | "server"`（默认 `"client"`）。
  - 仅图形客户端支持：`capture_screenshot`、`inspect_ui`、`interact_ui`、`multiplayer` 的 `connect`/`disconnect`（专服调用返回 `409`）。
  - `spawn_item` 路由到专服时传 `target: "server"`，并用 `placement` 或 `containerEntityId` 指定物品落点。
- **高频 C# 迭代优先用专服**：日常改逻辑、数值、AI、联机事件或查卸载泄漏，优先用 `target: "server"`（零客户端信任弹窗、支持 `reload_mod` 热重载）。
- **远程客户端冷启动授权流**：
  1. 完成第 0 节检查后，用 `game_status` 查看表单支持情况。离线时的 `approvalStatus` 和 `reason` 只辅助诊断 BarotraumaMCP 本身。缺少 `approve_dlls` 时先核对 Host 部署版本并重新连接 MCP 服务。
  2. 用 `approve_dlls {"action":"check"}` 只读查看待确认文件。已有表单支持时，用 `approve_dlls {"action":"request"}` 一次申请本批 DLL。`Approved` 表示已写入游戏信任记录，`PendingColdLaunch` 表示正在运行的客户端需冷启动。已获构建授权的文件可直接冷启动复核。不要仅因 DLL 已存在或来自外部构建就要求用户去游戏窗口确认。
  3. 需要冷启动时，若客户端正在运行，先正常 `stop_game`，再 `launch_game`。支持表单时，客户端冷启动也会主动询问未覆盖的 DLL。完成后立即复查第 0 节脚本，确认通过再继续测试。客户端确实不支持表单时，保留游戏原生确认途径。

---

## 2. 标准多人联机测试流程（必读）

> **关键前提**：务必确保**服务端与客户端的模组列表排序完全一致**（核心包如 `Vanilla` 在最前，其余常规内容包按相同顺序排列），否则客户端连接专服时会出现**连接超时**。

| 阶段 / 时机 | MCP 操作 | 必须执行的记录或检查 |
| --- | --- | --- |
| **1. 启动与主菜单基线** | 依次 `launch_game`（专服与客户端，配 `wait_ready_seconds`）；客户端在主菜单、专服在大厅时，**双端分别调用 `list_mods`** | 保存双端完整返回值，包括有序的 `packages` 与已加载的 `plugins`。先核对双端模组清单与顺序一致；若顺序不一致，先对齐再连服。 |
| **2. 连接专服** | 客户端调用 `multiplayer`，传 `action: "connect"`、`endpoint`（默认 `127.0.0.1:27015`，自定义端口填 `<host>:<port>`）、`name`（`<playerName>`）、本局 `password`（若有）及可选 `wait_connected_seconds` | 在服务端调用 `multiplayer {"target":"server","action":"clients"}`，等待并确认玩家出现在在线名单中。若连接超时，先比对双端 `list_mods` 顺序，再拉取双端 `get_console_logs`。 |
| **3. 进入 `NetLobbyScreen` 复核** | 客户端进入联机大厅后，**再次调用客户端 `list_mods`** | 按位置逐项比对**主菜单**与**大厅**的包名和路径。<br>• 更换模组组合后，采用新大厅实测的顺序更新客户端测试配置，再冷启动复核一次。<br>• 做故障对照时，保留顺序差异并完整记录。 |
| **4. 开始游戏（UI 点击流）** | 客户端调用 `inspect_ui` 按当前界面语言检索开始按钮（如 `query: "开始"` 或 `"Start"`），找到对应且含 `click` 动作的 `GUIButton`，将**本次返回的 `nodeId`** 传给 `interact_ui {"action":"click","nodeId":<id>}` | • 如有权限变更等前置弹窗，先确认关闭，再重新 `inspect_ui` 查开始按钮。<br>• 记录点击时间，并在专服 `get_console_logs {"target":"server"}` 中核对 `Client "<playerName>" started the round.`。<br>• 核对双端 `game_status` 的 `inRound` 均为 `true`。 |
| **5. 联机同步与网络验收** | 全图扫不同步：`diff_entity {"scope":"all","limit":20,"position_tolerance":5}`；查发包/积压/重传：`network_metrics`（`start` → 复现 → `read` → `stop`） | 移动实体的双端采样可能跨帧，需在静止或暂停后复查；记录 `desyncCount`、异常实体 ID 与差异字段。 |
| **6. 收尾离场** | 客户端 `multiplayer {"action":"disconnect"}` 回主菜单；专服 `end_round {"target":"server"}` 回大厅 | 确认双端回到 `mainMenu: true` 再进行下一轮测试或热重载。 |

---

## 3. 常用专项诊断流程

### 3.1 无头专服零弹窗测试与热重载

1. `launch_game {"target":"server","wait_ready_seconds":60}` → `start_sub_test {"target":"server","submarine":"Dugong"}`。若直接迭代外部修改的 `.sub`（如电路设计），传 `sub_path`（相对游戏目录或系统临时目录的 `.sub`）或 `submarine` + `refresh: true`，配合 `end_round_first: true` 单次调用即可读盘重载并重开测试。
2. 布置测试现场：`spawn_item` / `spawn_character` / `set_character_state` / `set_hull_state`；同回合反复复测用 `cleanup_entities {"target":"server","remove_dead":true,"repair_submarine":true}` 复位。
3. 改代码后：`end_round {"target":"server"}` → `reload_mod {"target":"server","mod":"<Mod>"}`（多 `.csproj` 时显式传 `project`）。
4. 结束时 `stop_game {"target":"server"}` 干净停服。

### 3.2 插件卸载泄漏定位（ALC 未回收）

当控制台提示插件未完全卸载，或 `plugin_unload` / `reload_mod` 返回 `503` 时：

1. 调用 `list_mods` 检查 `unloadingContexts` 是否仍有残留上下文。
2. 调用 `diagnose_unload {"mod":"<Mod>"}`（卸载前也可调用做预检，结果标注 `state: "loaded"` vs `"unloading"`）。
3. 按返回的 `findings`（涵盖 `harmony`、`native`、`console`、`dotnet`、`json`、`core` 六类保留源）和 `path` 逐项解除引用；若 `alive: true` 且 `findings` 为空，按 `hint` 排查线程栈、`GCHandle` 或 `ConditionalWeakTable`。
4. 修复后重新热重载或卸载，验证 `unloadingContexts` 清空。

### 3.3 逐帧战斗验收、UI 检查与热点剖析

- **逐帧与战斗遥测**：`pause_game {"paused":true}` → `combat_metrics {"action":"start","reset":true}` → 循环 `control_character` + `step_frames` + `capture_screenshot`（支持 `entityId` 聚焦或 `nodeId` 局部裁切）→ `combat_metrics {"action":"read"}`。
- **卡顿与内存分配剖析**：回合内 `profile_runtime {"action":"start","owner":"<ModOwner>"}` → 运行复现操作 → `read` 检查 `phases` 耗时占比、`patchedMethods` 的 `totalMs`/`p95Ms` 和精确 `allocatedBytesDelta`。
- **收尾清理**：测试完成后务必释放所有接管与采样钩子：`control_character {"action":"clear"}`、`pause_game {"paused":false}`，并 `stop` 活跃的 `combat_metrics`、`network_metrics`、`profile_runtime`。

---

## 4. 关键操作纪律

- **UI 节点现查现用**：`nodeId` 仅对最近一次 `inspect_ui` 有效；只要界面切屏或弹出/关闭对话框，必须重新 `inspect_ui` 后再调用 `interact_ui`。
- **增量读日志**：持续追踪日志时保存返回的 `seq` 作为下次 `since`；排查报错优先传 `level: "warning"` 或 `"error"`（与普通日志分池保留，不会被刷掉）。
- **崩溃复盘**：游戏崩溃后 `MCPHost` 仍在线，直接调用 `read_crash_logs`（按 `target` 区分客户端与服务端日志）。
- **冲突与来源检查**：排查多 Mod 覆盖用 `inspect_prefab {"include_xml":true}`（查看 `overrides` 链）和 `list_harmony_patches {"conflicts_only":true}`。
