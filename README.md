# Barotrauma Dev MCP

English | [简体中文](README.zh-CN.md)

A pure C#, zero-third-party-dependency [MCP (Model Context Protocol)](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports#stdio) toolchain for **Barotrauma 1.15+** mod development, with full support for **macOS / Windows / Linux** across both the **graphical Client** and the **headless DedicatedServer**.

External AI clients launch the standalone persistent host (`MCPHost/BarotraumaMCPHost.dll`) over stdio, which communicates with the in-game native plugin over localhost loopback HTTP. Even when the game exits, crashes, or restarts, the same MCP session can keep building mods, reading crash logs, or relaunching processes.

- **Protocol Compatibility**: MCP stdio `2025-11-25`, `2025-06-18`, `2025-03-26`, `2024-11-05`
- **Dual-Target Isolation**: Graphical client defaults to `127.0.0.1:27095`, headless dedicated server defaults to `127.0.0.1:27096`; switch targets within the same session via `target: "client" | "server"`
- **Cross-Platform Artifacts**: Root `MCPHost/` is cross-platform (.NET 8, rolls forward to newer major runtimes); plugins are laid out under `bin/{Mac,Windows,Linux}/{Client,Server}/` and fully registered in `PluginInfo.xml`

---

## Quick Start (macOS / Windows / Linux)

### 1. Place and Enable the Mod

Place this repository under `LocalMods/BarotraumaMCP` inside your Barotrauma game root directory:

| Platform | Default Game Root (`<GameDir>`) |
| --- | --- |
| **macOS** | `~/Library/Application Support/Steam/steamapps/common/Barotrauma/Barotrauma.app/Contents/MacOS` |
| **Windows** | `C:\Program Files (x86)\Steam\steamapps\common\Barotrauma` |
| **Linux** | `~/.local/share/Steam/steamapps/common/Barotrauma` |

Setup steps:
1. Make sure **.NET 8 or newer runtime or SDK** is installed (`dotnet --info` works).
2. Launch Barotrauma, check **BarotraumaMCP** under **Mods** in the main menu, and apply.
3. Enabled native C# plugins can be approved directly inside your agent. When enabling a mod for the first time in the game menu and applying immediately, you can also use the game's native approval dialog.

#### Approving Existing DLLs in Your Agent

After updating MCPHost, reconnect the `barotrauma` server. Confirm `approve_dlls` appears in the tool list and check `buildApprovalForm: true` via `game_status`. That field only indicates that the connection supports elicitation forms—use a client mode that requires human confirmation. T3 Code's Full Access mode may auto-approve forms, and the host cannot tell automatic approval apart from a manual click.

1. Call `approve_dlls {"action":"check"}` for a read-only check. The host inspects the enabled mod list in `config_player.xml` and verifies both Client and Server DLLs for the current platform, including primary and extra assemblies. External builds, repo pulls, copies, and Steam Workshop updates do not require rebuilding.
2. Call `approve_dlls {"action":"request"}` to review the full paths and SHA-256 hashes of new, moved, and modified files in a single form. Approval applies only to the exact listed versions. Missing files, out-of-bounds paths, and symlinks cannot be approved. Packages with `assemblies.sig` are listed under `nativeVerification` and verified by the game itself.
3. `Approved` means the hashes have been merged into `Data/approvedassemblies.xml`. If the game is currently running or confirmed builds are still waiting to be applied, `PendingColdLaunch` is returned. If the game is running, stop it cleanly with `stop_game` first, then cold-launch the client with `launch_game`. The host re-reads the manifest and re-verifies hashes on launch. Run `check` afterward—`UpToDate` means everything matches.

You can also cold-launch the client directly with `launch_game`. When forms are supported, the host applies confirmed builds before launch and prompts inside the session for any remaining unapproved DLLs. Declining, cancelling, or a two-minute timeout aborts that launch. Dedicated servers do not trigger this check. Launching directly from Steam or through a connection without form support falls back to the game's native prompt.

#### Approving DLLs Built Through the Host

When calling `build_mod`, if the locally compiled DLLs match the current platform's deployed files in the mod manifest and their contents changed, the host lists the project, DLL paths, and SHA-256 hashes in the session. You can choose:

- **Trust this build only** (`Approve` in T3, returns `once`). Prompts again the next time the DLL contents change.
- **Trust future builds of these DLLs from this project** (returns `always`). Automatically re-approves when the same project produces those DLLs again. Prompts again if a new DLL path is added or a different build project is used.
- **Reject or cancel**. The host records no approval. No response within two minutes is also treated as cancelled.

Build approvals are re-verified and applied on the next cold client launch via `launch_game`. Client builds triggered by `reload_mod` use the same confirmation flow, and when `fallback_restart: true` is allowed it can cold-restart to apply confirmed builds.

The host stores project trust rules and hashes pending cold launch in `Data/barotraumamcp-build-trust.xml` inside the local game directory. To revoke automatic future re-approval, shut down the host and remove the corresponding `Assembly` entry. `Deployed` only records deployed file paths and SHA-256 hashes waiting to be applied and does not grant re-approval rights. Specific versions already approved by the game are managed by the game's own trust records.

### 2. Configure Your AI Client (MCP)

The host entry point is `<ModDir>/MCPHost/BarotraumaMCPHost.dll`. On each platform, pass the `dotnet` path and the absolute path to this DLL (keep quotes when paths contain spaces; no hardcoded personal paths required).

**macOS / Linux (run from the mod root directory):**

```sh
host="$PWD/MCPHost/BarotraumaMCPHost.dll"
sdk="$(command -v dotnet)"

# Codex CLI
codex mcp add barotrauma -- "$sdk" "$host"

# Claude Code
claude mcp add --transport stdio barotrauma -- "$sdk" "$host"
```

**Windows (PowerShell, run from the mod root directory):**

```powershell
$hostDll = (Resolve-Path ".\MCPHost\BarotraumaMCPHost.dll").Path
$dotnet = (Get-Command dotnet).Source

# Codex CLI
codex mcp add barotrauma -- $dotnet $hostDll

# Claude Code
claude mcp add --transport stdio barotrauma -- $dotnet $hostDll
```

**Generic MCP JSON Configuration (Cursor / Windsurf / Other MCP Clients):**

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

> In **T3 Code**, you can ask the assistant to call `t3_mcp_server_update` to register a stdio server named `barotrauma` globally or for the current project, with the absolute path to `dotnet` as `command` and the absolute path to `BarotraumaMCPHost.dll` in `args`.

Once connected, call `game_status` to verify connectivity; you can also query `curl -fsS http://127.0.0.1:27095/health` (client) or `http://127.0.0.1:27096/health` (server). The internal loopback HTTP endpoint rejects requests carrying an `Origin` header, missing `Host`, or using a non-localhost `Host`.

### 3. Install the Companion Skill (Recommended)

This repository ships with a companion skill at [`.agents/skills/barotrauma-mcp/SKILL.md`](.agents/skills/barotrauma-mcp/SKILL.md), covering dual-target routing boundaries, remote cold-launch approval workflows, multiplayer mod-order alignment and lobby checks, unload-leak diagnostics, and runtime hotspot profiling.

AI tools that support `.agents/skills/` discover it automatically inside this repo. To make it available when working in **other mod repositories**, symlink or copy it into your client's global skills directory:

**macOS / Linux (run from the mod root directory; pick one or more clients):**

```sh
skill="$PWD/.agents/skills/barotrauma-mcp"

# Codex CLI / generic .agents
mkdir -p ~/.agents/skills && ln -sfn "$skill" ~/.agents/skills/barotrauma-mcp

# Claude Code
mkdir -p ~/.claude/skills && ln -sfn "$skill" ~/.claude/skills/barotrauma-mcp

# Antigravity / Gemini
mkdir -p ~/.gemini/config/skills && ln -sfn "$skill" ~/.gemini/config/skills/barotrauma-mcp
```

**Windows (PowerShell, run from the mod root directory; pick one or more clients):**

```powershell
$skill = (Resolve-Path ".\.agents\skills\barotrauma-mcp").Path

# Codex CLI / generic .agents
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

## Environment Variables

| Environment Variable | Component | Default Behavior |
| --- | --- | --- |
| `BAROTRAUMA_GAME_DIR` | Host | Walks upward from `MCPHost/` or the current working directory to find the game root containing `Barotrauma.dll` and `LocalMods/` |
| `BAROTRAUMA_MCP_URL` | Host | `http://127.0.0.1:27095` (graphical client endpoint) |
| `BAROTRAUMA_MCP_SERVER_URL` | Host | `http://127.0.0.1:27096` (headless dedicated server endpoint) |
| `BAROTRAUMA_MCP_PORT` | Client Plugin | Listens on `127.0.0.1:27095` (set `BAROTRAUMA_MCP_URL` to match if changed) |
| `BAROTRAUMA_MCP_SERVER_PORT` | Server Plugin | Listens on `127.0.0.1:27096` (set `BAROTRAUMA_MCP_SERVER_URL` to match if changed) |

---

## Building and Multi-Platform Deployment

The project follows the standard Barotrauma multi-platform plugin layout (`ClientProject` / `ServerProject` / `SharedProject` / `Solutions`).

### Single-Platform Build

```sh
# macOS
dotnet build Source/Solutions/OSXSolution.slnf -p:NuGetAudit=false --disable-build-servers -m:1

# Windows
dotnet build Source/Solutions/WindowsSolution.slnf -p:NuGetAudit=false --disable-build-servers -m:1

# Linux
dotnet build Source/Solutions/LinuxSolution.slnf -p:NuGetAudit=false --disable-build-servers -m:1
```

### All-Platform 6-Target Cross-Build

NuGet automatically restores `Barotrauma.ReferenceAssemblies.Vanilla.Publicized`, `Barotrauma.ReferenceAssemblies.Libraries`, `HarmonyX`, and `System.Collections.Immutable` (all compile-time `PrivateAssets="all"`, with zero runtime dependencies carried into outputs). No manual `-p:Refs` setup is needed—run a single command to build and deploy all 6 plugin targets and `MCPHost/`:

```sh
dotnet build Source/BarotraumaMCP.sln -p:NuGetAudit=false --disable-build-servers -m:1
```

### Directory Structure

| Path | Description |
| --- | --- |
| `PluginInfo.xml` | Native plugin manifest declaring all 6 entries across Mac / Windows / Linux × Client / Server (`notsyncedinmultiplayer="true"`) |
| `.agents/skills/barotrauma-mcp/` | Companion AI agent skill (`SKILL.md`) covering dual-target routing, multiplayer mod-order checks, and specialized debugging workflows |
| `MCPHost/` | Auto-deployed cross-platform stdio Host (`BarotraumaMCPHost.dll`, `.deps.json`, `.runtimeconfig.json`) |
| `bin/{Mac,Windows,Linux}/{Client,Server}/` | Auto-deployed native plugin outputs per platform (`.dll` + `.deps.json` only) |
| `Source/ClientProject/` | Client projects (`MacClient` / `WindowsClient` / `LinuxClient`) and graphics/input/UI sources |
| `Source/ServerProject/` | Server projects (`MacServer` / `WindowsServer` / `LinuxServer`) and DedicatedServer round sources |
| `Source/SharedProject/` | Shared plugin logic (HTTP bridge, logs, inspection, scene manipulation, pause, telemetry) and shared Host catalog/arguments/paths/JSON (`Catalog.cs`, `Arguments.cs`, `Paths.cs`, `WireJson.cs`) |
| `Source/HostProject/` | Cross-platform stdio Host (`GameHost.cs`, `LocalGame.cs`, `Program.cs`) |
| `Source/Solutions/` | `OSXSolution.slnf`, `WindowsSolution.slnf`, `LinuxSolution.slnf` |
| `Source/Tests/` | `Smoke` automated integration test suite and headless real-process verification |
| `Source/obj/` | Centralized intermediate build outputs (ignored via `.gitignore`) |

---

## Dual-Target Routing

Out of 36 tools, 33 accept `target: "client" | "server"` (defaulting to `"client"`). `build_mod` and `approve_dlls` run locally in the Host, and `diff_entity` reads both endpoints simultaneously—those three do not accept `target`.

- `target: "client"`: Controls the local graphical client (MCP port `27095`).
- `target: "server"`: Controls the local headless `DedicatedServer` (port `27096`). On the server, `mainMenu: true` indicates the multiplayer lobby; calling the 3 client-only graphical tools (`capture_screenshot`, `inspect_ui`, `interact_ui`) returns `409`.
- `spawn_item` preserves backwards compatibility with `target: "player_hand" | "player_inventory" | "world"`. When using `target` for `"client" | "server"` routing, specify the item destination with `placement` or `containerEntityId`.

---

## Tool Reference (36 Tools)

### Process, Build & Hot Reload

| Tool | Description |
| --- | --- |
| `game_status` | Queries the target process PID, plugin online state, active screen, round state, and unread log count. `health` includes `isMultiplayer`, `connecting`, `connected`, `localCharacterId`, and `clientCount`. `connected` is true after native handshake on the client and once the server instance is ready on a dedicated server (where `localCharacterId` is always `null`). When the plugin is offline, returns approval diagnostics (`Disabled` / `New` / `Moved` / `Modified` / `Approved`) |
| `launch_game` | Launches the local graphical client or `DedicatedServer` cross-platform. `wait_ready_seconds` defaults to `0` (max `60` seconds) |
| `approve_dlls` | `action: "check"` performs a read-only check of enabled DLLs; `action: "request"` confirms the current versions via an MCP form. Does not require building or launching the game |
| `stop_game` | Sends a graceful exit request to the selected process (native `quit` for an online server, AppKit on macOS, `CloseMainWindow` on Windows, `SIGTERM` on Linux) and waits up to 20 seconds for exit |
| `read_crash_logs` | Reads the latest client `crashreport*.log` or server `servercrashreport*.log` files (newest first). `limit` defaults to `3`, `max_chars` defaults to `12000` |
| `build_mod` | Auto-discovers the sole `.csproj` under `LocalMods/<mod>` when `project` is omitted. Explicit `project` accepts a relative `.csproj`, `.sln`, or `.slnf` path inside the mod and rejects traversal or symlinks. `configuration` supports `Debug` / `Release` with a 120-second timeout |
| `reload_mod` | Runs `unload → verify GC collection → build → reload & initialize` from the client main menu or server lobby; `build` defaults to `true`, `end_round_first` and `fallback_restart` default to `false` |
| `plugin_unload` | Unloads an enabled native plugin from the main menu/lobby and verifies `AssemblyLoadContext` collection across two blocking compacting full GCs with finalizer waits (unloading `BarotraumaMCP` itself is forbidden); returns 503 with retention diagnostics for that ALC if still alive |
| `plugin_load` | Loads and initializes an enabled native plugin from the main menu/lobby and returns console diagnostic logs from the load |

### Diagnostics, Inspection & Field Debugging

| Tool | Description |
| --- | --- |
| `get_console_logs` | Retains the latest 512 logs overall plus the latest 256 warnings and errors. `level` supports `all`, `warning`, or `error`; `query` performs case-insensitive non-empty substring matching. `limit` defaults to 100. Pass the returned `seq` as `since` for the next page; `more` indicates remaining matches and `truncated` indicates entries at that level were evicted past the cursor |
| `list_mods` | Lists enabled content packages (load order, paths, core flag), loaded native C# plugins and their unloadable state, plus any still-alive residual `unloadingContexts` |
| `diagnose_unload` | Scans residual unloading contexts (`unloading`) or a specified loaded plugin (`loaded`) for common strong-reference retention roots: Harmony patches, native `PluginLoader`/`PluginData` hooks, `DebugConsole.Commands`, core game static fields/events, `AppDomain`/`TimerQueue`, and `System.Text.Json` reflection caches. Supports `mod` (matched by package/folder/assembly name) and `force_gc` (default `true`); scanning itself holds no strong references |
| `list_harmony_patches` | Searches Harmony patches by `query` (method signature or owner), returning `kind`/`owner`/`priority`/`before`/`after` per patch; pass `conflicts_only: true` to return only methods patched by ≥2 distinct owners |
| `inspect_prefab` | Looks up `item`, `character`, `affliction`, `talent`, `structure`, `job`, `submarine`, or `event` by `identifier` (exact match first; submarines match by name). `overrides` lists declaring packages and paths in effective priority order (empty array if declared once). `include_xml: true` attaches up to 4000 characters of `xml` plus `xmlTruncated` (`xml` is `null` for submarines) |
| `inspect_entity` | Queries entities by `id` or `query`. `detail` defaults to `summary`. `full` adds `details`: for characters, vitals, afflictions sorted by descending strength, held/inventory/equipped items (up to 64), and AI target; for items, wiring panel pins, receivers, and latest signals (`null` if none); for hulls, fire positions and sizes (up to 16), open gap count, and lethal pressure |
| `diff_entity` | Concurrently compares items, characters, or hulls across client and server. Supports exact checks by `id` or 1–20 `ids` (0–65535), or omits IDs to scan the whole map by `scope` (`all`/`characters`/`items`/`hulls`, default `all`) and `limit` (1–100, default 20), returning only desynced entries sorted by single-side absence, differing field count, position delta, and ID. `position_tolerance` defaults to 5 (0–1000); other numeric fields use absolute tolerance 0.001 |
| `set_component_field` | Mutates a public instance field or property on an in-round entity (supports `bool`/`int`/`float`/`string` and `{"x":10,"y":5}`), returning the previous and read-back values |
| `run_console_command` | Executes a native console command in the target process and returns the immediate log delta |

### Round Control & Test Harness Loop

| Tool | Description |
| --- | --- |
| `multiplayer` | From the client main menu, `action: "connect"` connects directly. Accepts `endpoint` (default `127.0.0.1:27015`; port defaults to 27015 when omitted), `name`, `password`, and `wait_connected_seconds` (0–30, default 0 returns immediately). `disconnect` leaves multiplayer and returns to the main menu. `clients` lists player ID, name, character, team, ping, in-game state, owner, and permissions on either multiplayer peer (client also includes `isLocal`) |
| `start_sub_test` | `submarine` defaults to `Dugong`, or pass `sub_path` to load a `.sub` file directly from disk inside the game directory or temp directory (mutually exclusive with `submarine`; validates `.sub` extension and rejects traversal/symlinks). When loading by name, pass `refresh: true` to bypass in-memory cache and reload from disk. Pass `end_round_first: true` to automatically end an active round before starting (invalid or corrupt files are rejected before ending the current round). Client `mode` defaults to `test` (also supports `sandbox`); server defaults to `sandbox` (`mission` requires compatible co-op mission types enabled in the lobby). Non-empty `level_seed` sets the level seed |
| `end_round` | Returns the client to the main menu (campaigns only save-and-exit at friendly outposts via vanilla logic); runs native `EndGame` on the server to return to the lobby |
| `spawn_item` | Spawns an item by world coordinates, `containerEntityId`, or character `placement`. Character placements support `player_hand`, `player_inventory`, `world`, and five equipment slots (`head`, `inner_clothes`, `outer_clothes`, `card`, `bag`). Pass `characterId` on a dedicated server or to target a specific NPC. Equipping requires a compatible empty slot and cleans up the temporary item with `409` on failure. Supports `condition` (0–100%) and `quality` (0–3) |
| `spawn_character` | Spawns a character by `species` at absolute `x/y` coordinates, or at `offset_x/offset_y` (default `150/0`) relative to a character (current player by default; pass `characterId` on server or for a specific NPC), with optional `team` (`None` / `FriendlyNPC` / `Team1`) |
| `set_character_state` | Modifies character state (`characterId` required on server; defaults to current player on client): combine `heal_all: true`, `afflictions: [{"identifier":"burn","strength":12}]`, and cross-hull world-space `teleport: {"x":10,"y":5}` |
| `set_hull_state` | Locates a hull in singleplayer or dedicated server rounds via `hullId` or `characterId` (mutually exclusive; may be omitted on client to target the controlled character's current hull). Pass at least one change: `water_percent`, `oxygen_percent` (0–100), `fire` (`ignite` or `extinguish`), and/or `breach: true`. `fire_size` (width 10–200, default 50) applies only when igniting. Breaching damages an associated wall section (`409` if no breachable section exists). Returns water/oxygen percentages, fire count, open gap count, and breached wall ID |
| `cleanup_entities` | Quickly resets a test scene within the same round: combine `ids: [...]` to remove specific entities, `remove_dead: true` to clear dead NPCs, and `repair_submarine: true` to repair main sub walls and devices, drain water, extinguish fires, and restore full oxygen |

### Frame Stepping, Input & Combat/Performance Telemetry

| Tool | Description |
| --- | --- |
| `pause_game` | `paused: true` freezes world updates (inspection, rendering, and screenshots continue running); `false` resumes |
| `step_frames` | Advances `1–60` native 60 Hz fixed simulation steps while paused, returning the step count and latest `roundTime`. On an empty dedicated server, pass `accelerated: true` to skip real-time waits between fixed steps |
| `control_character` | `aim` aims at coordinates or `targetEntityId`; `shoot` fires by duration or `shots`; `reload` reloads. `select_slot` selects hotbar 0–9, right hand 10, or left hand 11. `move` requires `direction` (`left`/`right`/`up`/`down`), accepts `run` and `crouch`, default 500 ms. `use` accepts `mode` (`use`/`select`/`deselect`) and `targetEntityId`, default 200 ms. `duration_ms` ranges from 16 to 5000. `drop` drops by `slot` or `itemId` (defaults to first held item). `clear` releases inputs and restores AI if enabled prior to takeover. Multiplayer clients can only control the local player; use `characterId` on the server |
| `get_perf_stats` | Reports recent/peak Update time, item/character/hull counts, managed memory, and per-generation GC counts (plus FPS and particle count on client). In multiplayer, `network` reports connected player count, native ping in ms (`null` until sampled) and latest server-acknowledged client entity event ID on client, or buffered entity event count on server (`null` in singleplayer) |
| `network_metrics` | On-demand in-round `start`/`read`/`stop` (optional `reset`, `limit` 1–50 default 20) multiplayer network sampling: entity event creation/send/receive counts and top rankings, server event queue and per-client unacknowledged peak counts, client ACK deltas and ping, plus actual sent/received bytes/packets and reliable-channel retransmit stats. Sampling patches are automatically removed on stop, round end, or disconnect |
| `profile_runtime` | On-demand in-round `start`/`read`/`stop` (`start` accepts optional `owner` substring filter, `include_phases` default `true`, `max_methods` 1–64 default 32; `limit` 1–50 default 20; optional `reset`) profiling of full-frame Update, 7 core main-loop phases, and patched methods: call counts, total/avg/max/P95 (last 128 samples) durations, exact managed allocation byte deltas, and GC deltas (plus FPS on client). Zero-allocation hot path; temporary patches auto-clean on stop or round end |
| `combat_metrics` | `start` / `read` / `stop` (optional `reset: true`) sampling of projectiles fired, character and structure hit damage, latest 50 events and affliction deltas, window FPS, peak Update time, and GC deltas |

### Graphical UI & Native Screenshots (Client Only)

| Tool | Description |
| --- | --- |
| `capture_screenshot` | Captures a PNG at the end of Draw. Supports cropping by `crop` (`x`/`y`/`width`/`height`), cropping to a live UI node's pixel rect via `nodeId` (`padding` 0–200, default 8), or focusing on an `entityId` for one frame (optional `zoom` 0.25–4, camera restored afterward). The three modes are mutually exclusive. `max_side` is 1–2560 (default 1280). `save_path` can write a new PNG inside the mod directory or system temp directory |
| `inspect_ui` | Returns `nodeId`, pixel bounds, text, `overflowsParent`, and `actions` for screen, dialog, and HUD controls, plus control-specific `toolTip`, scroll progress `value`, and `options` summary (up to 32 items with selected index). Supports `query`, `max_depth`, `max_nodes`, and `only_visible` |
| `interact_ui` | Targets a control by `nodeId` or uniquely matching `query`. `click` activates buttons, checkboxes, or list items. `set_text` writes `text` (empty string clears; password echo is masked) with optional `submit`. `select` picks a list or dropdown item by 0-based `index` or exact `option` label. `scroll` sets progress via `value` (0–1). Ambiguous or truncated queries return candidates and an error flag |

---

## Typical Development Workflows

### 1. Headless Dedicated Server Zero-Popup Loop (Recommended for Logic / Balance Iteration)

With BarotraumaMCP enabled, a dedicated server with no connected clients suppresses the 120-second "everyone incapacitated" auto-end countdown. Vanilla rules resume once a client connects. You can still return an empty server to the lobby with `end_round` or shut it down with `stop_game`.

1. Launch the server and wait until ready: `launch_game {"target":"server","wait_ready_seconds":60}` → `game_status {"target":"server"}`
2. Start a test submarine: `start_sub_test {"target":"server","submarine":"Dugong"}` (poll until `inRound: true`)
3. Set up and iterate on the scene:
   - Spawn a container and load parts/ammo inside it: `spawn_item {"target":"server","identifier":"toolbox","x":0,"y":0}` → `spawn_item {"target":"server","identifier":"batterycell","containerEntityId":123}`
   - Adjust character afflictions/position: `set_character_state {"target":"server","characterId":456,"afflictions":[{"identifier":"burn","strength":20}]}`
   - Reset between runs inside the same round: `cleanup_entities {"target":"server","remove_dead":true,"repair_submarine":true}`
4. After editing your target mod, return to lobby and hot-reload: `end_round {"target":"server"}` → `reload_mod {"target":"server","mod":"YourMod","project":"Source/ServerProject/MacServer.csproj"}`
5. Shut down cleanly when finished: `stop_game {"target":"server"}`

### 2. Graphical Client Auto-Firing, Frame-by-Frame Screenshots & UI Verification

1. In a singleplayer `Dugong` round, equip the player with a weapon and spawn ammo plus a target (replace `123` below with the actual target entity ID).
2. `control_character {"action":"reload"}` → `pause_game {"paused":true}` → `combat_metrics {"action":"start","reset":true}`.
3. Loop `control_character {"action":"shoot","targetEntityId":123,"shots":1}`, `step_frames {"frames":1}`, and `capture_screenshot {}`, then inspect each projectile hit, affliction delta, and remaining health via `combat_metrics {"action":"read"}`.
4. Release control when done: `control_character {"action":"clear"}`, `combat_metrics {"action":"stop"}`, `pause_game {"paused":false}`.
5. Use `inspect_ui {"query":"GUIButton"}` to locate clickable nodes, optionally preview the region with `capture_screenshot {"nodeId":12}`, then click via `interact_ui {"action":"click","nodeId":12}`.

### 3. Local Client & Dedicated Server Sync Comparison

1. Start both peers: `launch_game {"target":"server","wait_ready_seconds":60}` followed by `launch_game {"wait_ready_seconds":60}`.
2. From the client main menu, connect via `multiplayer {"action":"connect","name":"Tester","wait_connected_seconds":30}` (include `password` if set on the server). Verify the roster with `multiplayer {"target":"server","action":"clients"}`.
3. Once connected, start a round: `start_sub_test {"target":"server","submarine":"Dugong"}`. After `game_status` reports `inRound: true` on both sides, look up a real item ID with `inspect_entity {"target":"server","query":"toolbox","limit":1}`.
4. Scan the entire map for desynced entities with `diff_entity {"scope":"all","limit":20,"position_tolerance":5}` or inspect a single ID (`{"id":123}`). Sampling moving entities across peers can span frames, so re-check once stationary. Sample multiplayer traffic and event backlogs with `network_metrics {"target":"server","action":"start"}` → `read` → `stop`.
5. Disconnect the client back to the main menu with `multiplayer {"action":"disconnect"}`, then end the server round with `end_round {"target":"server"}`.

### 4. Unload-Leak Diagnosis & Runtime Hotspot Profiling

1. If unloading fails or the console warns that a plugin did not fully unload, call `list_mods {}` to inspect `unloadingContexts`, then call `diagnose_unload {"mod":"YourMod"}` to inspect remaining Harmony patches, native hooks, console commands, core game static references, timers, and JSON reflection caches (also usable as a pre-check on loaded plugins before unloading).
2. To investigate in-round hitches or high allocations, run `profile_runtime {"target":"server","action":"start","owner":"YourMod"}` → step frames or trigger actions → `profile_runtime {"target":"server","action":"read"}` to inspect phase shares, method total/avg/max/P95 timings, and exact managed allocation deltas, then `stop` to remove temporary patches.

---

## Automated Tests (Smoke)

```sh
# Full Smoke suite (protocol, two-cycle native Client/Server ALC unload verification, 6-platform paths & approval diagnostics, and live headless DedicatedServer verification)
dotnet run --project Source/Tests/Smoke.csproj --no-build

# Re-run only the live headless DedicatedServer verification
dotnet run --project Source/Tests/Smoke.csproj --no-build -- --dedicated
```

- Smoke runs inside an isolated temporary directory with dedicated ports and config; it never modifies player saves or `config_player.xml`, and cleans up the temp directory while verifying no leftover processes remain.
- On Apple Silicon, loading the game's bundled x64 runtime requires Rosetta and an x64 `dotnet` installation.
