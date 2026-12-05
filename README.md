# Barotrauma Dev MCP

在 macOS 的 Barotrauma **1.15.34.1** 中编译和热重载原生 C# Mod，查询最终生效的 Prefab、实体及 UI 布局，并把游戏画面作为 PNG 直接送回 MCP 客户端。

外部客户端通过 stdio 启动 `BarotraumaMCPHost.dll`。Host 在客户端会话期间持续运行，通过本机 HTTP 调用游戏内插件。游戏退出、崩溃或重启后，同一会话仍可编译项目、查崩溃报告、启动游戏。协议支持 `2025-11-25`、`2025-06-18`、`2025-03-26`、`2024-11-05`。[MCP stdio 规范](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports#stdio)

## 构建与启用

将本目录放在 `Barotrauma.app/Contents/MacOS/LocalMods/BarotraumaMCP`。使用 .NET 8 或更高版本 SDK，并准备 .NET 8 引用程序集。在模组根目录构建 Client、Host 和 Smoke，再运行集成测试。

```sh
dotnet build Source/BarotraumaMCP.sln -p:NuGetAudit=false --disable-build-servers -m:1
dotnet run --project Source/Tests/Smoke.csproj --no-build
```

单独构建并部署 macOS 游戏插件可使用解决方案筛选器。

```sh
dotnet build Source/Solutions/OSXSolution.slnf -p:NuGetAudit=false --disable-build-servers -m:1
```

默认从本机游戏目录读取引用和游戏版本。若要使用自定义引用，可向构建命令传入 `-p:Refs=/path/to/Refs`，其中 `OSX/` 存放 `Barotrauma.dll` 和 `BarotraumaCore.dll`。

| 目录 | 用途 |
| --- | --- |
| `Source/ClientProject/ClientSource/` | 游戏内插件，默认引用本机游戏目录的 DLL |
| `Source/SharedProject/SharedSource/` | Client 和 Host 共用的参数、路径及 JSON 处理代码 |
| `Source/HostProject/HostSource/` | 独立 stdio Host 及两端共用的工具目录 `Catalog.cs` |
| `Source/Tests/` | Smoke 集成测试 |
| `Source/obj/` | 集中构建中间产物 |
| `MCPHost/` | 构建自动部署的独立 stdio Host（`BarotraumaMCPHost.dll` 及运行配置） |
| `bin/Mac/Client/` | 供原生加载器使用的 Client DLL 和同名 `.deps.json` |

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
| `BAROTRAUMA_MCP_PORT` | 游戏 | 监听 `127.0.0.1:27095`，改端口后同步更改 Host URL |

连接后调用 `game_status`。其中 `running` 表示找到了安装目录对应的游戏进程，`online` 表示插件回应了健康检查。也可直接检查内部端点 `curl -fsS http://127.0.0.1:27095/health`。内部接口拒绝带 `Origin`、缺少 `Host` 或使用非本机 `Host` 的请求。拥有本机访问权限的程序可调用开发工具，构建目标应为信任的本地项目。

## 工具

| 工具 | 参数与结果 |
| --- | --- |
| `game_status` | 进程 PID、插件在线状态、当前画面、回合状态以及待读日志数 |
| `launch_game` | 通过 macOS 打开本地客户端。`wait_ready_seconds` 默认 0，最长等待 60 秒 |
| `stop_game` | 向对应客户端发送正常退出请求，等待最多 20 秒，超时报告仍在运行 |
| `read_crash_logs` | 最近的 `crashreport*.log`，按修改时间倒序。`limit` 默认 3，`max_chars` 默认每份 12000，返回截断标志 |
| `build_mod` | `mod` 为 LocalMods 下的文件夹名。`project` 为包内相对 csproj 路径，存在多个工程时必填。`configuration` 默认 Debug，可选 Release。返回退出码、耗时、输出末尾及超时标志，限时 120 秒 |
| `reload_mod` | `mod`、可选 `project`。`build` 默认 true，`end_round_first` 和 `fallback_restart` 默认 false。返回卸载、回收、构建、重载结果及诊断 |
| `get_console_logs` | 启用时按顺序导入原生控制台仍保存的历史与待显示消息，随后实时接收，环形缓冲保留最近 512 条。`since` 为上次的 `seq`，`level` 为 all、warning 或 error，`limit` 默认 100。`more` 表示仍有下一页，`truncated` 表示旧记录已滚出 |
| `list_mods` | 已启用包的顺序、名称、路径和核心包标记，另列出当前原生 C# 程序集和可卸载状态 |
| `list_harmony_patches` | `query` 匹配方法签名或 Owner ID，`limit` 默认 50。分别列出 prefix、postfix、transpiler、finalizer 的所有者 |
| `inspect_prefab` | `category` 为 item、character、affliction、talent，`identifier` 可传关键词。`limit` 默认 10。精确 ID 优先，包含生效来源与属性摘要 |
| `inspect_entity` | 输入 `id` 或 `query`，按名或 identifier 查询 Item、Character、Hull。`limit` 默认 5。物品附组件类型、浅层字段和容器物品 ID |
| `set_component_field` | `entityId`、`component`、`field`、`value`。写入单人回合的公共实例字段或属性，返回旧值与实际读回值。支持 bool、int、float、string 及 `{"x":10,"y":5}` 形式的 Vector2 |
| `capture_screenshot` | 读取下一次 Draw 末尾的原生帧。可传左上角像素 `crop: {x,y,width,height}`，宽高为 0 时取到对应边缘。`max_side` 默认 1280，上限 2560。返回 MCP 图像和尺寸。可选 `save_path` 在本模组目录或 /tmp 下新建文件，父目录须存在 |
| `inspect_ui` | 返回当前屏幕、弹窗及 HUD 的控件类型、文本、像素矩形、子数量、`overflowsParent`、`nodeId` 和 `clickable`。支持 `query`，默认 `max_depth=6`、`max_nodes=120`、`only_visible=true` |
| `click_ui` | 用 `nodeId` 或唯一匹配的 `query` 激活原生按钮、切换勾选框。多匹配时返回候选及 ID。重新检查 UI 或按关键词点击会刷新 ID。长按确认按钮只可检查 |
| `pause_game` | 在单人回合的游戏画面传 `paused:true` 冻结世界，传 `false` 解除测试暂停。检查、渲染及截屏继续运行 |
| `step_frames` | 测试暂停时推进 `frames` 个原生 60 Hz 固定步，默认 1，范围 1–60。完成后返回 `frames` 和以秒计的 `roundTime`，世界继续暂停 |
| `control_character` | 默认控制当前角色，可指定 `characterId`。`aim` 采用世界坐标 `aim:{x,y}` 或 `targetEntityId` 跟踪目标。`shoot` 可沿用瞄点，`duration_ms` 默认 300，允许 16–5000；也可用 `shots` 限制成功发射的弹丸数，最长 5 秒。一次原生齐射会发完该批弹丸。`reload` 从角色物品栏装入一次兼容弹药或交换单个弹匣。`select_slot` 的 `slot` 为 0–9 快捷栏、10 右手、11 左手。`clear` 立即释放测试输入 |
| `get_perf_stats` | 原生瞬时与平滑 FPS、最近及插件加载以来最长的 GameMain.Update 毫秒数、物品/角色/舱室/活跃粒子数量、托管内存字节及 GC 0/1/2 代累计次数 |
| `combat_metrics` | 单人回合中 `start` 开始新窗口，`read` 读取，`stop` 停采并保留结果。采样中重复 `start` 保留数据，`reset:true` 清空计数。统计实际发射的弹丸、角色攻击命中、结构攻击命中、活力及墙段损伤差值，附最近 50 条事件（每次最多 12 种伤势变化）、窗口平均/最低 FPS、最长 Update 及各代 GC 增量 |
| `start_sub_test` | 在主菜单用原生 TestMode 开始单人回合，`submarine` 默认 Dugong |
| `end_round` | 从单人测试回合返回主菜单。战役仅在原版允许保存退出的友好前哨站自动保存退出 |
| `run_console_command` | 在单人环境执行 `command`，返回执行期间的控制台增量。延迟消息可继续用日志游标读取 |
| `spawn_item` | `identifier`、`target`（player_hand、player_inventory、world），可选世界坐标 `x/y`、耐久百分比 `condition`、`quality` 0–3。返回实体 ID、位置及容器 |
| `spawn_character` | `species`，可选绝对世界坐标 `x/y`，否则使用玩家位置加 `offset_x/offset_y`（默认 150/0）。`team` 可选 None、FriendlyNPC、Team1 |
| `plugin_unload` | 仅主菜单。按 `mod` 找到已启用包，调用原生卸载并短时检查上下文回收。保护 BarotraumaMCP 自身 |
| `plugin_load` | 仅主菜单。按 `mod` 加载并完成已启用包的原生插件初始化，带回本次控制台诊断 |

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
