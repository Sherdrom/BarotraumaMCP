using System.Text.Json;

namespace BarotraumaMCP;

internal static class Catalog
{
    private static readonly object Text = new { type = "string", minLength = 1 };
    private static readonly object Bool = new { type = "boolean" };
    private static readonly object Number = new { type = "number" };
    private static readonly object Id = Int(0, 65535), Node = Int(1, int.MaxValue), Slot = Int(0, 11), Duration = Int(16, 5000), Shots = Int(1, 65535);
    private static readonly object Coordinate = new { type = "number", minimum = -(double)float.MaxValue, maximum = (double)float.MaxValue };
    private static readonly object Point = Schema(new { x = Coordinate, y = Coordinate }, "x", "y");
    private static object Int(int min, int max) => new { type = "integer", minimum = min, maximum = max };
    private static object Choice(params string[] values) => new { type = "string", @enum = values };
    private static object Schema(object properties, params string[] required) => new { type = "object", properties, required, additionalProperties = false };
    private static JsonElement Tool(string name, string description, object properties, params string[] required) =>
        Describe(name, description, Schema(properties, required));
    private static JsonElement Describe(string name, string description, object inputSchema) =>
        JsonSerializer.SerializeToElement(WireJson.Value(new { name, description, inputSchema }));
    private static object Forms(object properties, string[] required, object[] oneOf, params string[][] conflicts) =>
        new { type = "object", properties, required, additionalProperties = false, oneOf,
            allOf = conflicts.Select(keys => new { not = new { required = keys } }).ToArray() };

    internal static readonly JsonElement[] Tools =
    [
        Tool("game_status", "Check the client process and plugin health, screen, round and unread console count.", new { }),
        Tool("launch_game", "Launch the local macOS client. Optionally wait for plugin health (default 0 seconds).", new { wait_ready_seconds = Int(0, 60) }),
        Tool("stop_game", "Request normal application termination and confirm exit.", new { }),
        Tool("read_crash_logs", "Read the newest crashreport logs, bounded per file.", new { limit = Int(1, 10), max_chars = Int(1, 65536) }),
        Tool("build_mod", "Build a project in a trusted LocalMods folder. Specify project if multiple projects exist.", new { mod = Text, project = Text, configuration = Choice("Debug", "Release") }, "mod"),
        Tool("reload_mod", "At the main menu unload the plugin, build (default true) and load again. Ending rounds and cold restart are opt-in.", new { mod = Text, build = Bool, project = Text, end_round_first = Bool, fallback_restart = Bool }, "mod"),
        Tool("get_console_logs", "Read console entries after since. Continue with the returned seq.", new { since = new { type = "integer", minimum = 0 }, level = Choice("all", "warning", "error"), limit = Int(1, 200) }),
        Tool("list_mods", "List enabled packages in load order and native C# plugins.", new { }),
        Tool("list_harmony_patches", "Find patched method signatures and Harmony owners.", new { query = Text, limit = Int(1, 200) }),
        Tool("inspect_prefab", "Inspect the effective prefab by ID or substring.", new { category = Choice("item", "character", "affliction", "talent"), identifier = Text, limit = Int(1, 50) }, "category", "identifier"),
        Tool("inspect_entity", "Inspect an Item, Character or Hull. Supply id or query.", new { id = Int(0, 65535), query = Text, limit = Int(1, 20) }),
        Tool("set_component_field", "Set a public instance member. Supply a bool, integer, float, string or {x,y} vector.", new { entityId = Int(0, 65535), component = Text, field = Text, value = new { } }, "entityId", "component", "field", "value"),
        Tool("capture_screenshot", "Capture the next frame. Crop in top-left pixels (zero extent means to the edge), shrink longest side (default 1280), optionally create a new PNG in this mod or /tmp.", new { crop = Schema(new { x = Int(0, int.MaxValue), y = Int(0, int.MaxValue), width = Int(0, int.MaxValue), height = Int(0, int.MaxValue) }), max_side = Int(1, 2560), save_path = Text }),
        Tool("inspect_ui", "Inspect active screen, dialogs and HUD controls with pixel bounds and parent overflow.", new { query = Text, max_depth = Int(0, 24), max_nodes = Int(1, 500), only_visible = Bool }),
        Describe("click_ui", "Activate a live button or tick box by snapshot ID or unique text/type.", Forms(new { nodeId = Node, query = Text }, [],
            [Schema(new { nodeId = Node }, "nodeId"), Schema(new { query = Text }, "query")], ["nodeId", "query"])),
        Tool("pause_game", "Freeze or resume the single-player world while rendering and inspection continue.", new { paused = Bool }, "paused"),
        Tool("step_frames", "Advance 1..60 fixed world updates while test-paused. Waits for completion.", new { frames = Int(1, 60) }),
        Describe("control_character", "Aim or shoot at world coordinates or an entity, reload, equip quick slot 0..9 or hand 10 (right)/11 (left), or release input.", Forms(
            new { action = Choice("aim", "shoot", "reload", "select_slot", "clear"), characterId = Id, aim = Point, targetEntityId = Id,
                duration_ms = Duration, shots = Shots, slot = Slot }, ["action"],
            [Schema(new { action = Choice("aim"), characterId = Id, aim = Point, duration_ms = Duration }, "action", "aim"),
             Schema(new { action = Choice("aim"), characterId = Id, targetEntityId = Id, duration_ms = Duration }, "action", "targetEntityId"),
             Schema(new { action = Choice("shoot"), characterId = Id, aim = Point, targetEntityId = Id, duration_ms = Duration, shots = Shots }, "action"),
             Schema(new { action = Choice("select_slot"), characterId = Id, slot = Slot }, "action", "slot"),
             Schema(new { action = Choice("reload", "clear"), characterId = Id }, "action")],
            ["aim", "targetEntityId"], ["duration_ms", "shots"])),
        Tool("get_perf_stats", "Read render FPS, update timings, entity and particle counts and managed GC stats.", new { }),
        Tool("combat_metrics", "Start, read or stop single-player combat and performance sampling. Reset clears the window.", new { action = Choice("start", "read", "stop"), reset = Bool }, "action"),
        Tool("start_sub_test", "Start a single-player TestMode round from the main menu (default Dugong).", new { submarine = Text }),
        Tool("end_round", "Return to the main menu from single-player, saving a campaign via the native quit path.", new { }),
        Tool("run_console_command", "Execute a single-player F3 command and read its immediate output.", new { command = Text }, "command"),
        Tool("spawn_item", "Spawn an item in world display coordinates or put it in player inventory/hands. Condition is a percentage.", new { identifier = Text, target = Choice("player_hand", "player_inventory", "world"), x = Number, y = Number, condition = new { type = "number", minimum = 0, maximum = 100 }, quality = Int(0, 3) }, "identifier"),
        Tool("spawn_character", "Spawn a character at world x/y or at an offset from the player (default 150,0).", new { species = Text, x = Number, y = Number, offset_x = Number, offset_y = Number, team = Choice("FriendlyNPC", "None", "Team1") }, "species"),
        Tool("plugin_unload", "Unload an enabled native plugin at the main menu and check its collectible context.", new { mod = Text }, "mod"),
        Tool("plugin_load", "Load and finalize an enabled native plugin at the main menu and read diagnostics.", new { mod = Text }, "mod")
    ];

    internal static void Validate(string name, JsonElement args)
    {
        var tool = Array.Find(Tools, t => t.GetProperty("name").ValueEquals(name));
        if (tool.ValueKind == JsonValueKind.Undefined) throw new ArgumentException("Unknown tool: " + name);
        ValidateValue(args, tool.GetProperty("inputSchema"), "arguments");
    }

    private static void ValidateValue(JsonElement v, JsonElement spec, string key)
    {
        if (!spec.TryGetProperty("type", out var type)) return;
        bool valid = type.GetString() switch
        {
            "boolean" => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "string" => v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()),
            "object" => v.ValueKind == JsonValueKind.Object,
            "integer" => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out _),
            "number" => v.ValueKind == JsonValueKind.Number && double.IsFinite(v.GetDouble()),
            _ => false
        };
        if (!valid || (spec.TryGetProperty("enum", out var options) && !options.EnumerateArray().Any(o => o.ValueEquals(v.GetString()))) ||
            (spec.TryGetProperty("minimum", out var min) && v.GetDouble() < min.GetDouble()) ||
            (spec.TryGetProperty("maximum", out var max) && v.GetDouble() > max.GetDouble())) throw new ArgumentException("Invalid " + key);
        if (v.ValueKind != JsonValueKind.Object) return;
        foreach (var req in spec.GetProperty("required").EnumerateArray())
            if (!v.TryGetProperty(req.GetString()!, out _)) throw new ArgumentException("Missing " + req.GetString());
        foreach (var p in v.EnumerateObject())
        {
            if (!spec.GetProperty("properties").TryGetProperty(p.Name, out var s)) throw new ArgumentException("Unknown argument: " + p.Name);
            ValidateValue(p.Value, s, p.Name);
        }
        if (spec.TryGetProperty("oneOf", out var forms) && forms.EnumerateArray().Count(MatchesForm) != 1)
            throw new ArgumentException("Invalid argument combination: " + string.Join(", ", v.EnumerateObject().Select(p => p.Name)));
        if (spec.TryGetProperty("allOf", out var conflicts))
            foreach (var conflict in conflicts.EnumerateArray())
            {
                var keys = conflict.GetProperty("not").GetProperty("required");
                if (keys.EnumerateArray().All(k => v.TryGetProperty(k.GetString()!, out _)))
                    throw new ArgumentException("Conflicting arguments: " + keys);
            }
        bool MatchesForm(JsonElement form)
        {
            try { ValidateValue(v, form, key); return true; }
            catch (ArgumentException) { return false; }
        }
    }
}
