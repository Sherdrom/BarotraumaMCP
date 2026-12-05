# Barotrauma Dev MCP

为 Barotrauma **1.15.34.1** 的图形客户端和无头 DedicatedServer 提供本地 Mod 开发工具，支持 macOS、Windows 和 Linux。可通过同一个 MCP 会话管理两个进程、测试回合、查询 Prefab 和实体，以及从图形客户端取得 PNG 截图。

外部客户端通过 stdio 启动 `BarotraumaMCPHost.dll`。Host 在客户端会话期间持续运行，通过本机 HTTP 调用游戏内插件。游戏退出、崩溃或重启后，同一会话仍可编译项目、查崩溃报告、启动游戏。协议支持 `2025-11-25`、`2025-06-18`、`2025-03-26`、`2024-11-05`。[MCP stdio 规范](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports#stdio)

## 构建与启用

将本目录放在游戏根目录的 `LocalMods/BarotraumaMCP`。macOS 游戏根目录为 `Barotrauma.app/Contents/MacOS`，Windows 和 Linux 为 Steam 的 Barotrauma 安装目录。使用 .NET 8 或更高版本 SDK，并准备 .NET 8 引用程序集。

从模组根目录执行本机平台对应的命令。每个筛选器会构建并部署 Client、Server 和 Host，同时编译 Smoke。

```sh
# macOS
dotnet build Source/Solutions/OSXSolution.slnf -p:NuGetAudit=false --disable-build-servers -m:1
# Windows
dotnet build Source/Solutions/WindowsSolution.slnf -p:NuGetAudit=false --disable-build-servers -m:1
# Linux
dotnet build Source/Solutions/LinuxSolution.slnf -p:NuGetAudit=false --disable-build-servers -m:1
```

本机构建从 `GameDir` 读取游戏 DLL。一次交叉构建六个插件时，向完整解决方案传入引用包的绝对路径，或相对命令运行目录的路径。引用包的 `OSX/`、`Windows/`、`Linux/` 各含该平台的 `Barotrauma.dll`、`DedicatedServer.dll`、`BarotraumaCore.dll`。通用依赖和三个平台的 MonoGame DLL 放在引用包根目录。运行 Smoke 还需要本机游戏及 DedicatedServer。

```sh
dotnet build Source/BarotraumaMCP.sln -p:Refs=/path/to/Refs -p:NuGetAudit=false --disable-build-servers -m:1
dotnet run --project Source/Tests/Smoke.csproj --no-build
```

| 目录 | 用途 |
| --- | --- |
| `Source/ClientProject/ClientSource/` | 图形、输入与客户端 UI |
| `Source/ServerProject/ServerSource/` | DedicatedServer 专属回合操作 |
| `Source/SharedProject/SharedSource/` | 双端插件共用 HTTP、日志、检查及场景工具，根目录包含 Host 共用的参数、路径及 JSON 代码 |
| `Source/HostProject/HostSource/` | 独立 stdio Host 及两端共用的工具目录 `Catalog.cs` |
| `Source/Tests/` | Smoke 集成测试 |
| `Source/obj/` | 集中构建中间产物 |
| `MCPHost/` | 构建自动部署的独立 stdio Host（`BarotraumaMCPHost.dll` 及运行配置） |
| `bin/{Mac,Windows,Linux}/{Client,Server}/` | 对应平台的原生插件 DLL 和同名 `.deps.json` |

在游戏主菜单的「模组」中启用 **BarotraumaMCP**，应用更改，按游戏提示授权本地 C# 插件。Host 只依赖 BCL，以 .NET 8 为目标，机器只有更高主版本的运行时时可向前滚动。

## 连接 AI 客户端

在模组根目录运行以下命令，任选正在使用的客户端。DLL 的绝对路径作为一个参数传递，可包含空格。

```sh
host="$PWD/MCPHost/BarotraumaMCPHost.dll"
sdk="$(command -v dotnet)"

codex mcp add barotrauma -- "$sdk" "$host"
claude mcp add --transport stdio barotrauma -- "$sdk" "$host"
```

本机部署后的 Host 绝对路径为

```text
/Users/sherd/Library/Application Support/Steam/steamapps/common/Barotrauma/Barotrauma.app/Contents/MacOS/LocalMods/BarotraumaMCP/MCPHost/BarotraumaMCPHost.dll
```

在 T3 Code 中可让代理「为当前项目添加名为 barotrauma 的 stdio MCP 服务」。将上面 `sdk` 的绝对路径交给 `command`，将 `host` 的绝对路径作为 `args` 数组的唯一元素。T3 的 `t3_mcp_server_update` 接受这两个字段。[Claude Code 本地 stdio 配置](https://code.claude.com/docs/en/mcp#option-3-add-a-local-stdio-server)

| 环境变量 | 设置位置 | 默认行为 |
| --- | --- | --- |
| `BAROTRAUMA_GAME_DIR` | Host | 从 Host 或工作目录向上寻找包含 `Barotrauma.dll` 和 `LocalMods/` 的游戏目录 |
| `BAROTRAUMA_MCP_URL` | Host | `http://127.0.0.1:27095` |
| `BAROTRAUMA_MCP_SERVER_URL` | Host | `http://127.0.0.1:27096` |
| `BAROTRAUMA_MCP_SERVER_PORT` | DedicatedServer | 监听 `127.0.0.1:27096`，改端口后同步更改 Host URL |
| `BAROTRAUMA_MCP_PORT` | 游戏 | 监听 `127.0.0.1:27095`，改端口后同步更改 Host URL |

连接后调用 `game_status`。其中 `running` 表示找到了安装目录对应的游戏进程，`online` 表示插件回应了健康检查。也可直接检查内部端点 `curl -fsS http://127.0.0.1:27095/health`。内部接口拒绝带 `Origin`、缺少 `Host` 或使用非本机 `Host` 的请求。拥有本机访问权限的程序可调用开发工具，构建目标应为信任的本地项目。

## 双端路由

除离线构建 `build_mod` 外，各工具均可传 `target:"client"` 或 `target:"server"`，默认连接客户端。对服务端调用 `capture_screenshot`、`inspect_ui`、`click_ui`、`control_character` 会立即返回 409。服务端的 `mainMenu` 表示已回到联机大厅。服务端原生加载已启用包，客户端冷启动和变更 DLL 的审批由游戏处理。

1. 调用 `launch_game {"target":"server","wait_ready_seconds":60}`，再用 `game_status {"target":"server"}` 核对健康信息与 PID。
2. 调用 `start_sub_test {"target":"server","submarine":"Dugong"}`。服务端使用原生 Sandbox 多人回合，收到 `startRequested` 后轮询状态至 `inRound:true`。
3. 调用 `spawn_item {"target":"server","identifier":"toolbox","x":0,"y":0}`，以返回 ID 替换下例中的 123，再调用 `spawn_item {"target":"server","identifier":"batterycell","containerEntityId":123}`。
4. 使用 `end_round {"target":"server"}` 返回大厅，使用 `reload_mod {"target":"server","mod":"ExampleMod","project":"Source/ServerProject/MacServer.csproj"}` 重载目标服务端插件。实验结束时调用 `stop_game {"target":"server"}`。

## 工具

| 工具 | 参数与结果 |
| --- | --- |
| `game_status` | 进程 PID、插件在线状态、当前画面、回合状态以及待读日志数 |
| `launch_game` | 启动所选平台的本地客户端或 DedicatedServer。`wait_ready_seconds` 默认 0，最长等待 60 秒 |
| `stop_game` | 向选中的进程发送正常退出请求，在线服务端执行原生 quit，等待最多 20 秒，超时报告仍在运行 |
| `read_crash_logs` | 客户端 `crashreport*.log` 或服务端 `servercrashreport*.log`，按修改时间倒序。`limit` 默认 3，`max_chars` 默认每份 12000，返回截断标志 |
| `build_mod` | `mod` 为 LocalMods 下的文件夹名。`project` 为包内相对 csproj 路径，存在多个工程时必填。`configuration` 默认 Debug，可选 Release。返回退出码、耗时、输出末尾及超时标志，限时 120 秒 |
| `reload_mod` | `mod`、可选 `project`。`build` 默认 true，`end_round_first` 和 `fallback_restart` 默认 false。返回卸载、回收、构建、重载结果及诊断 |
| `get_console_logs` | 启用时按顺序导入原生控制台仍保存的历史与待显示消息，随后实时接收，环形缓冲保留最近 512 条。`since` 为上次的 `seq`，`level` 为 all、warning 或 error，`limit` 默认 100。`more` 表示仍有下一页，`truncated` 表示旧记录已滚出 |
| `list_mods` | 已启用包的顺序、名称、路径和核心包标记，另列出当前原生 C# 程序集和可卸载状态 |
| `list_harmony_patches` | `query` 匹配方法签名或 Owner ID，`limit` 默认 50。保留四类补丁的 owner 列表，`patches` 逐项返回 kind、owner、priority、before、after。传 `conflicts_only:true` 仅列出至少两个不同 owner 的方法 |
| `inspect_prefab` | `category` 为 item、character、affliction、talent，`identifier` 可传关键词。`limit` 默认 10。精确 ID 优先，包含生效来源与属性摘要 |
| `inspect_entity` | 输入 `id` 或 `query`，按名或 identifier 查询 Item、Character、Hull。`limit` 默认 5。物品附组件类型、浅层字段和容器物品 ID |
| `set_component_field` | `entityId`、`component`、`field`、`value`。写入测试回合的公共实例字段或属性，返回旧值与实际读回值。支持 bool、int、float、string 及 `{"x":10,"y":5}` 形式的 Vector2 |
| `capture_screenshot` | 读取下一次 Draw 末尾的原生帧。可传左上角像素 `crop: {x,y,width,height}`，宽高为 0 时取到对应边缘。`max_side` 默认 1280，上限 2560。返回 MCP 图像和尺寸。可选 `save_path` 在本模组目录或临时目录（Windows 为系统临时目录，macOS/Linux 为 /tmp）下新建文件，父目录须存在 |
| `inspect_ui` | 返回当前屏幕、弹窗及 HUD 的控件类型、文本、像素矩形、子数量、`overflowsParent`、`nodeId` 和 `clickable`。支持 `query`，默认 `max_depth=6`、`max_nodes=120`、`only_visible=true` |
| `click_ui` | 用 `nodeId` 或唯一匹配的 `query` 激活原生按钮、切换勾选框。多匹配时返回候选及 ID。重新检查 UI 或按关键词点击会刷新 ID。长按确认按钮只可检查 |
| `pause_game` | 在客户端单人回合或服务端运行中的回合传 `paused:true` 冻结世界，传 `false` 解除测试暂停。检查、渲染及截屏继续运行 |
| `step_frames` | 测试暂停时推进 `frames` 个原生 60 Hz 固定步，默认 1，范围 1–60。完成后返回 `frames` 和以秒计的 `roundTime`，世界继续暂停 |
| `control_character` | 默认控制当前角色，可指定 `characterId`。`aim` 采用世界坐标 `aim:{x,y}` 或 `targetEntityId` 跟踪目标。`shoot` 可沿用瞄点，`duration_ms` 默认 300，允许 16–5000；也可用 `shots` 限制成功发射的弹丸数，最长 5 秒。一次原生齐射会发完该批弹丸。`reload` 从角色物品栏装入一次兼容弹药或交换单个弹匣。`select_slot` 的 `slot` 为 0–9 快捷栏、10 右手、11 左手。`clear` 立即释放测试输入 |
| `get_perf_stats` | 最近及最长更新耗时、物品/角色/舱室数量、托管内存及各代 GC 次数。客户端另含渲染 FPS 和活跃粒子数 |
| `combat_metrics` | 回合中 `start` 开始新窗口，`read` 读取，`stop` 停采并保留结果。采样中重复 `start` 保留数据，`reset:true` 清空计数。统计实际发射的弹丸、角色攻击命中、结构攻击命中、活力及墙段损伤差值，附最近 50 条事件（每次最多 12 种伤势变化）、窗口平均/最低 FPS、最长 Update 及各代 GC 增量 |
| `start_sub_test` | 客户端在主菜单开启 TestMode，服务端在大厅请求开始 Sandbox，`submarine` 默认 Dugong |
| `end_round` | 客户端返回主菜单，服务端执行原生 EndGame。客户端战役仅在原版允许保存退出的友好前哨站自动保存退出 |
| `run_console_command` | 在所选进程执行 `command`，返回执行期间的控制台增量。延迟消息可继续用日志游标读取 |
| `spawn_item` | `identifier`、`target`（player_hand、player_inventory、world），原有三种 target 放置值仍然有效。双端路由时用 `placement` 指定放置位置。也可用 `containerEntityId` 直接装入目标的兼容槽位，失败会清理临时物品并返回 409。可选世界坐标 `x/y`、耐久百分比 `condition`、`quality` 0–3。返回实体 ID、位置及容器 |
| `set_character_state` | 服务端传 `characterId`，客户端默认当前控制角色。可组合 `heal_all:true`、`afflictions:[{"identifier":"burn","strength":12}]` 和世界坐标 `teleport:{"x":10,"y":5}`。返回实际位置、舱室、活力及伤病 |
| `cleanup_entities` | 可组合 `ids:[123,124]`、`remove_dead:true` 和 `repair_submarine:true`。指定实体及死亡非玩家角色进入原生移除队列；修复主潜艇墙段和可维修设备，抽干舱室，返回各项数量 |
| `spawn_character` | `species`，可选绝对世界坐标 `x/y`，否则使用玩家位置加 `offset_x/offset_y`（默认 150/0）。`team` 可选 None、FriendlyNPC、Team1 |
| `plugin_unload` | 客户端主菜单或服务端大厅。按 `mod` 找到已启用包，调用原生卸载并短时检查上下文回收。保护 BarotraumaMCP 自身 |
| `plugin_load` | 客户端主菜单或服务端大厅。按 `mod` 加载并完成已启用包的原生插件初始化，带回本次控制台诊断 |

## 改代码、热重载、截屏验收

1. 修改目标 Mod 的 C# 源码，调用 `game_status`。游戏离线时可先用 `build_mod` 查编译错误，再用 `launch_game {"wait_ready_seconds":60}` 启动。若启动崩溃，用同一会话调用 `read_crash_logs`。
2. 在主菜单调用 `reload_mod {"mod":"ExampleMod","project":"Source/ExampleMod.csproj"}`，将示例名和路径换为本地目标。Host 先核对已加载的原生插件，再卸载、确认回收、构建、加载并完成初始化。构建失败时查看退出码及旧 DLL 的恢复结果。原生初始化抛异常时，工具会卸载未完成初始化的插件并带回错误日志。此流程更新 C# 程序集；XML 内容包调整使用游戏的模组应用流程。
3. 调用 `start_sub_test {"submarine":"Dugong"}`，用 `spawn_item` 取得物品 ID，再用 `inspect_entity` 查看实际组件和字段。通过 `set_component_field` 调整实例后，可直接检查效果。需要重新编译时，用 `end_round` 返回主菜单，或在重载参数中明确指定 `end_round_first:true`。
4. 用 `inspect_ui {"query":"GUIButton"}` 获取控件坐标，随后调用 `capture_screenshot {"max_side":1280}`，或把像素矩形传入 `crop`。如果没有 Draw 帧，截屏会超时；恢复渲染后可重试。

回环请求在 Update 或 Draw 队列中等待最多 3 秒，过期请求会丢弃。原生加载或回收失败时，显式启用 `fallback_restart:true` 可让 Host 正常退出对应进程、按需构建、启动并检查目标插件。多个工程、路径越界、自卸载或不在主菜单等参数和前置条件错误会直接报告。

## 自动射击、逐帧截屏与 UI 点击

在单人测试回合中为角色装备枪械并备好匹配弹药。以下示例的 `123` 换成实际目标实体 ID。

1. 调用 `control_character {"action":"reload"}` 装弹，再调用 `pause_game {"paused":true}` 和 `combat_metrics {"action":"start"}`。
2. 连续发送 `control_character {"action":"shoot","targetEntityId":123,"shots":1}`、`step_frames {"frames":1}`、`capture_screenshot {}`。按需重复步进和截屏，读取 `combat_metrics {"action":"read"}` 对照命中、伤势及剩余血量。射击和瞄准按实际经过的时间到期，暂停期间同样计时；两次观察间隔超过 5 秒时重新发送输入。
3. 调用 `control_character {"action":"clear"}`、`combat_metrics {"action":"stop"}` 和 `pause_game {"paused":false}`。结束回合或卸载插件也会释放这三种状态。
4. 调用 `inspect_ui {"query":"GUIButton"}`，从结果选取 `clickable:true` 的节点，把它的 ID 交给 `click_ui {"nodeId":12}`。也可直接传 `click_ui {"query":"按钮文字"}`。检查返回的 `handled`、`screen`、`dialogs` 和 `selected`，需要看界面时再截屏。

## 自动测试范围

Smoke 在工作区内创建临时游戏目录，启动真实 stdio Host，在随机回环端口通过游戏自带的 x64 运行时和原生加载器装载已构建的插件。Apple Silicon 需要 Rosetta 和 x64 dotnet。测试检查四个协议版本、工具清单、进程路径识别、离线编译与日志、HTTP 边界、原生控制台、Prefab 与 GUIFrame 越界、dummy 插件从 v1 到 v2 的行为变化，编译失败恢复、初始化异常清理，以及两次 MCP 插件卸载后的端口、补丁和上下文。临时目录在结束时清除。

第二期 Smoke 用真实 GUIButton 回调、原生按键查询和无图形的计数屏幕检查点击、输入清理、暂停及步数。遥测测试检查采样窗口与补丁安装和移除。图像测试使用已知 RGBA 像素驱动插件编码和实际 HTTP/stdio 回传，逐块校验 PNG 与写盘内容。完整物理世界、弹道伤害与真实显卡帧需要运行图形客户端验收。

第三期 Smoke 对两端各执行两次原生 PluginLoadContext 加载、调用和卸载回收。随后在临时游戏目录运行真实 DedicatedServer，通过部署的 Host 检查日志、大厅、回合操作、热重载及正常退出。临时服务器使用独立的游戏、查询与插件端口，以及单独的包列表和存档目录。单独复跑无头实机验证可用 `dotnet run --project Source/Tests/Smoke.csproj --no-build -- --dedicated`。
