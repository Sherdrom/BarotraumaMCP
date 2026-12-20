using System.Text.Json;

namespace BarotraumaMCP;

internal static class Catalog
{
    private static readonly object Text = new { type = "string", minLength = 1 };
    private static readonly object AnyText = new { type = "string", minLength = 0 };
    private static readonly object Bool = new { type = "boolean" };
    private static readonly object Number = new { type = "number" };
    private static readonly object Id = Int(0, 65535), Node = Int(1, int.MaxValue), Slot = Int(0, 11), Duration = Int(16, 5000), Shots = Int(1, 65535);
    private static readonly object Index = Int(0, int.MaxValue), Padding = Int(0, 200);
    private static readonly object Percent = new { type = "number", minimum = 0, maximum = 100 };
    private static readonly object Progress = new { type = "number", minimum = 0, maximum = 1 };
    private static readonly object Zoom = new { type = "number", minimum = 0.25, maximum = 4 };
    private static readonly object Direction = Choice("left", "right", "up", "down"), UseMode = Choice("use", "select", "deselect");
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

    internal static bool ClientOnly(string name) => name is "capture_screenshot" or "inspect_ui" or "interact_ui";

    internal static bool ServerTarget(JsonElement args) => args.TryGetProperty("target", out var value) && value.ValueEquals("server");

    // spawn_item predates routing. Its three placement values remain valid on the default client.
    internal static JsonElement GameArguments(JsonElement args)
    {
        if (!args.TryGetProperty("target", out var target) || target.GetString() is not ("client" or "server")) return args;
        return JsonSerializer.SerializeToElement(args.EnumerateObject().Where(p => p.Name != "target").ToDictionary(p => p.Name, p => p.Value));
    }

    internal static object Advertise(JsonElement tool)
    {
        string name = tool.GetProperty("name").GetString()!;
        var spec = tool.GetProperty("inputSchema");
        var properties = spec.GetProperty("properties").EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
        if (name is not ("build_mod" or "approve_dlls" or "diff_entity")) properties["target"] = name == "spawn_item"
            ? Choice("client", "server", "world", "player_hand", "player_inventory") : Choice("client", "server");
        return new { name, description = tool.GetProperty("description"), inputSchema = new { type = "object", properties,
            required = spec.GetProperty("required"), additionalProperties = false } };
    }

    private static readonly object MaxSide = Int(1, 2560);
    private static readonly object Crop = Schema(new { x = Index, y = Index, width = Index, height = Index });

    private static readonly object SyncIds = new { type = "array", items = Id, minItems = 1, maxItems = 20 };
    private static readonly object Tolerance = new { type = "number", minimum = 0, maximum = 1000, @default = 5 };
    private static readonly object ScanScope = new { type = "string", @enum = new[] { "all", "characters", "items", "hulls" }, @default = "all" };
    private static readonly object ScanLimit = new { type = "integer", minimum = 1, maximum = 100, @default = 20 };
    private static readonly object ConnectWait = Int(0, 30);
    private static readonly object MetricsLimit = new { type = "integer", minimum = 1, maximum = 50, @default = 20 };
    private static readonly object MaxMethods = new { type = "integer", minimum = 1, maximum = 64, @default = 32 };
    private static readonly object IncludePhases = new { type = "boolean", @default = true };

    internal static readonly JsonElement[] Tools =
    [
        Describe("multiplayer", "Connect from the client menu (default 127.0.0.1:27015), disconnect to menu, or list online clients on either side. Optional wait polls for the native handshake.", Forms(
            new { action = Choice("connect", "disconnect", "clients"), endpoint = Text, name = Text, password = AnyText, wait_connected_seconds = ConnectWait }, ["action"],
            [Schema(new { action = Choice("connect"), endpoint = Text, name = Text, password = AnyText, wait_connected_seconds = ConnectWait }, "action"),
             Schema(new { action = Choice("disconnect", "clients") }, "action")])),
        Describe("diff_entity", "Compare server and client snapshots of one id or up to 20 ids, or scan a scope for the most severe desyncs (default all, limit 20). World position tolerance defaults to 5.", Forms(
            new { id = Id, ids = SyncIds, scope = ScanScope, limit = ScanLimit, position_tolerance = Tolerance }, [],
            [Schema(new { id = Id, position_tolerance = Tolerance }, "id"), Schema(new { ids = SyncIds, position_tolerance = Tolerance }, "ids"),
             Schema(new { scope = ScanScope, limit = ScanLimit, position_tolerance = Tolerance })])),
        Tool("game_status", "Check the selected process and plugin health, screen, round, multiplayer connection, client count and unread console count.", new { }),
        Tool("launch_game", "Launch the local client or dedicated server. Client cold start requests MCP confirmation for unapproved enabled DLLs when forms are supported. Optionally wait for plugin health (default 0 seconds).", new { wait_ready_seconds = Int(0, 60) }),
        Tool("approve_dlls", "Check or request user confirmation for current versions of new, moved or modified enabled DLLs on disk, including client and server DLLs. No build or game required. While running, approved versions are applied on the next client cold launch via MCP.", new { action = Choice("check", "request") }, "action"),
        Tool("stop_game", "Request normal application termination and confirm exit.", new { }),
        Tool("read_crash_logs", "Read the newest crashreport logs, bounded per file.", new { limit = Int(1, 10), max_chars = Int(1, 65536) }),
        Tool("build_mod", "Build a .csproj, .sln or .slnf in a trusted LocalMods folder. Without project, exactly one .csproj is required.", new { mod = Text, project = Text, configuration = Choice("Debug", "Release") }, "mod"),
        Tool("reload_mod", "At the client menu or server lobby unload the plugin, build (default true) and load again. Ending rounds and cold restart are opt-in.", new { mod = Text, build = Bool, project = Text, end_round_first = Bool, fallback_restart = Bool }, "mod"),
        Tool("get_console_logs", "Read console entries after since. Warnings and errors have independent retention from info. query matches text case-insensitively. Continue with the returned seq.", new { since = new { type = "integer", minimum = 0 }, level = Choice("all", "warning", "error"), query = Text, limit = Int(1, 200) }),
        Tool("list_mods", "List enabled packages in load order, native C# plugins and surviving unloading contexts.", new { }),
        Tool("diagnose_unload", "Inspect retention paths for unloading contexts. Supply a package, directory or assembly name to include loaded plugins. force_gc defaults to true.", new { mod = Text, force_gc = new { type = "boolean", @default = true } }),
        Tool("list_harmony_patches", "Find patched methods, owners and execution ordering.", new { conflicts_only = Bool, query = Text, limit = Int(1, 200) }),
        Tool("inspect_prefab", "Inspect the effective prefab by ID or substring.", new { category = Choice("item", "character", "affliction", "talent", "structure", "job", "submarine", "event"), identifier = Text, include_xml = Bool, limit = Int(1, 50) }, "category", "identifier"),
        Tool("inspect_entity", "Inspect an Item, Character or Hull. Supply id or query. Full detail adds health, inventory, wiring or hull hazards.", new { id = Id, query = Text, detail = Choice("summary", "full"), limit = Int(1, 20) }),
        Tool("set_component_field", "Set a public instance member. Supply a bool, integer, float, string or {x,y} vector.", new { entityId = Int(0, 65535), component = Text, field = Text, value = new { } }, "entityId", "component", "field", "value"),
        Describe("capture_screenshot", "Capture a frame, optionally cropped in pixels, cropped to a UI node (padding defaults to 8), or focused on an entity for this draw only.", Forms(
            new { crop = Crop, nodeId = Node, padding = Padding, entityId = Id, zoom = Zoom, max_side = MaxSide, save_path = Text }, [],
            [Schema(new { crop = Crop, max_side = MaxSide, save_path = Text }),
             Schema(new { nodeId = Node, padding = Padding, max_side = MaxSide, save_path = Text }, "nodeId"),
             Schema(new { entityId = Id, zoom = Zoom, max_side = MaxSide, save_path = Text }, "entityId")])),
        Tool("inspect_ui", "Inspect active UI nodes, their actions, bounds, tooltips, scroll values and option summaries.", new { query = Text, max_depth = Int(0, 24), max_nodes = Int(1, 500), only_visible = Bool }),
        Describe("interact_ui", "Click, set text (optional submit), select by index or exact option label, or scroll to value 0..1. Supply nodeId or a unique query.", Forms(
            new { action = Choice("click", "set_text", "select", "scroll"), nodeId = Node, query = Text, text = AnyText, submit = Bool, index = Index, option = Text, value = Progress }, ["action"],
            [Schema(new { action = Choice("click"), nodeId = Node }, "nodeId"),
             Schema(new { action = Choice("click"), query = Text }, "query"),
             Schema(new { action = Choice("set_text"), nodeId = Node, text = AnyText, submit = Bool }, "nodeId", "text"),
             Schema(new { action = Choice("set_text"), query = Text, text = AnyText, submit = Bool }, "query", "text"),
             Schema(new { action = Choice("select"), nodeId = Node, index = Index }, "nodeId", "index"),
             Schema(new { action = Choice("select"), query = Text, index = Index }, "query", "index"),
             Schema(new { action = Choice("select"), nodeId = Node, option = Text }, "nodeId", "option"),
             Schema(new { action = Choice("select"), query = Text, option = Text }, "query", "option"),
             Schema(new { action = Choice("scroll"), nodeId = Node, value = Progress }, "nodeId", "value"),
             Schema(new { action = Choice("scroll"), query = Text, value = Progress }, "query", "value")])),
        Tool("pause_game", "Freeze or resume world updates and keep the selected plugin responsive.", new { paused = Bool }, "paused"),
        Tool("step_frames", "Advance 1..60 fixed world updates while test-paused. On an empty dedicated server accelerated skips pacing between updates. Waits for completion.", new { frames = Int(1, 60), accelerated = Bool }),
        Describe("control_character", "Aim or shoot at world coordinates or an entity, move, use/select/deselect, drop, reload, equip quick slot 0..9 or hand 10 (right)/11 (left), or release input. Server requires characterId; multiplayer client controls its own character.", Forms(
            new { action = Choice("aim", "shoot", "reload", "select_slot", "move", "use", "drop", "clear"), characterId = Id, aim = Point, targetEntityId = Id,
                duration_ms = Duration, shots = Shots, slot = Slot, direction = Direction, run = Bool, crouch = Bool, mode = UseMode, itemId = Id }, ["action"],
            [Schema(new { action = Choice("aim"), characterId = Id, aim = Point, duration_ms = Duration }, "action", "aim"),
             Schema(new { action = Choice("aim"), characterId = Id, targetEntityId = Id, duration_ms = Duration }, "action", "targetEntityId"),
             Schema(new { action = Choice("shoot"), characterId = Id, aim = Point, targetEntityId = Id, duration_ms = Duration, shots = Shots }, "action"),
             Schema(new { action = Choice("select_slot"), characterId = Id, slot = Slot }, "action", "slot"),
             Schema(new { action = Choice("move"), characterId = Id, direction = Direction, run = Bool, crouch = Bool, duration_ms = Duration }, "direction"),
             Schema(new { action = Choice("use"), characterId = Id, mode = UseMode, targetEntityId = Id, duration_ms = Duration }),
             Schema(new { action = Choice("drop"), characterId = Id, slot = Slot, itemId = Id }),
             Schema(new { action = Choice("reload", "clear"), characterId = Id }, "action")],
            ["aim", "targetEntityId"], ["duration_ms", "shots"], ["slot", "itemId"])),
        Tool("get_perf_stats", "Read update timings, entity counts and GC statistics. Multiplayer includes native network stats. Clients also report render FPS and particles.", new { }),
        Tool("network_metrics", "Start, read or stop network sampling in a round. Reset clears the window. Counts accepted entity events, sends (including repeats) and receives. Transport values are null when unavailable.", new { action = Choice("start", "read", "stop"), reset = Bool,
            limit = MetricsLimit }, "action"),
        Describe("profile_runtime", "Time round updates, core phases and whole patched methods (including their patches). Owner is a case-insensitive substring. P95 uses the latest 128 calls. Stop before changing sampling options. Reset starts an empty window.", Forms(
            new { action = Choice("start", "read", "stop"), reset = Bool, owner = Text, include_phases = IncludePhases, max_methods = MaxMethods, limit = MetricsLimit }, ["action"],
            [Schema(new { action = Choice("start"), reset = Bool, owner = Text, include_phases = IncludePhases, max_methods = MaxMethods, limit = MetricsLimit }, "action"),
             Schema(new { action = Choice("read", "stop"), reset = Bool, limit = MetricsLimit }, "action")])),
        Tool("combat_metrics", "Start, read or stop combat and performance sampling. Reset clears the window.", new { action = Choice("start", "read", "stop"), reset = Bool }, "action"),
        Tool("start_sub_test", "Start a round on Dugong, a named submarine, or a .sub file path (sub_path). Set refresh: true to reload a named submarine from disk, or end_round_first: true to end an active round first. Client: test (default) or sandbox. Server: sandbox (default) or mission.", new { submarine = Text, sub_path = Text, refresh = Bool, end_round_first = Bool, mode = Choice("test", "sandbox", "mission"), level_seed = Text }),
        Tool("end_round", "Return to the server lobby or client main menu. The client uses its native campaign save path.", new { }),
        Tool("run_console_command", "Execute a native console command and read its immediate output.", new { command = Text }, "command"),
        Tool("spawn_item", "Spawn in world coordinates, in a character's hands/inventory or an empty wearable slot (default controlled player; supply characterId on server or for NPCs), or in containerEntityId. Use placement for destination when target selects client/server. Condition is a percentage.", new { identifier = Text, target = Choice("player_hand", "player_inventory", "world"), placement = Choice("player_hand", "player_inventory", "world", "head", "inner_clothes", "outer_clothes", "card", "bag"), characterId = Id, containerEntityId = Id, x = Number, y = Number, condition = Percent, quality = Int(0, 3) }, "identifier"),
        Tool("set_character_state", "Heal, apply afflictions or teleport a character in world coordinates. Server requires characterId.", new { characterId = Id, heal_all = Bool, teleport = Point,
            afflictions = new { type = "array", items = Schema(new { identifier = Text, strength = new { type = "number", minimum = 0, maximum = (double)float.MaxValue } }, "identifier", "strength"), minItems = 1 } }),
        Tool("set_hull_state", "Set water or oxygen percent, ignite or extinguish fires, or breach a wall. Choose hullId or characterId (client defaults to controlled character). fire_size is the ignition width, default 50.", new { hullId = Id, characterId = Id,
            water_percent = Percent, oxygen_percent = Percent, fire = Choice("ignite", "extinguish"), fire_size = new { type = "number", minimum = 10, maximum = 200 }, breach = Bool }),
        Tool("cleanup_entities", "Queue entities for removal, clear dead NPCs or repair and drain the main submarine.", new { ids = new { type = "array", items = Id, minItems = 1 }, remove_dead = Bool, repair_submarine = Bool }),
        Tool("spawn_character", "Spawn a character at world x/y or at an offset from a character (default controlled player, or characterId on server/for NPCs; default offset 150,0).", new { species = Text, characterId = Id, x = Number, y = Number, offset_x = Number, offset_y = Number, team = Choice("FriendlyNPC", "None", "Team1") }, "species"),
        Tool("plugin_unload", "Unload an enabled native plugin at the client menu or server lobby and check its collectible context.", new { mod = Text }, "mod"),
        Tool("plugin_load", "Load and finalize an enabled native plugin at the client menu or server lobby and read diagnostics.", new { mod = Text }, "mod")
    ];

    internal static void Validate(string name, JsonElement args)
    {
        var tool = Array.Find(Tools, t => t.GetProperty("name").ValueEquals(name));
        if (tool.ValueKind == JsonValueKind.Undefined) throw new ArgumentException("Unknown tool: " + name);
        bool server = false;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("target", out var target) && name is not ("build_mod" or "approve_dlls" or "diff_entity"))
        {
            if (target.ValueKind != JsonValueKind.String) throw new ArgumentException("Invalid target");
            server = target.ValueEquals("server");
            if (server && ClientOnly(name)) throw new ArgumentException("Game 409: " + name + " requires a graphical client.");
            if (target.GetString() is "client" or "server") args = GameArguments(args);
            else if (name != "spawn_item") throw new ArgumentException("Invalid target");
        }
        ValidateValue(args, tool.GetProperty("inputSchema"), "arguments");
        if (name == "multiplayer" && server && !args.GetProperty("action").ValueEquals("clients"))
            throw new ArgumentException("Game 409: connect and disconnect require a graphical client.");
        if (name == "multiplayer" && args.TryGetProperty("endpoint", out var endpoint)) _ = ServerAddress(endpoint.GetString()!);
        bool Has(string key) => args.TryGetProperty(key, out _);
        if (name == "set_hull_state")
        {
            if (Has("hullId") && Has("characterId")) throw new ArgumentException("Choose hullId or characterId.");
            if (Has("fire_size") && args.Text("fire", "") != "ignite") throw new ArgumentException("fire_size requires fire: ignite.");
            if (!Has("water_percent") && !Has("oxygen_percent") && !Has("fire") && !args.Flag("breach"))
                throw new ArgumentException("Supply water_percent, oxygen_percent, fire or breach: true.");
        }
        if (name == "set_character_state" && !args.Flag("heal_all") && !Has("teleport") && !Has("afflictions"))
            throw new ArgumentException("Supply heal_all, teleport or afflictions.");
        if (name == "cleanup_entities" && !Has("ids") && !args.Flag("remove_dead") && !args.Flag("repair_submarine"))
            throw new ArgumentException("Supply ids, remove_dead or repair_submarine.");
        if (name == "spawn_item" && (Has("target") && Has("placement") ||
            Has("containerEntityId") && (Has("target") || Has("placement") || Has("characterId") || Has("x") || Has("y")) ||
            Has("characterId") && (Has("x") || Has("y"))))
            throw new ArgumentException("Specify a single item destination.");
        if (name == "spawn_character" && Has("characterId") && (Has("x") || Has("y")))
            throw new ArgumentException("Specify either world coordinates or characterId.");
        if (name == "start_sub_test")
        {
            if (Has("submarine") && Has("sub_path")) throw new ArgumentException("Specify either submarine or sub_path.");
            if (Has("sub_path") && !args.Text("sub_path").EndsWith(".sub", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("sub_path must end with .sub.");
        }
    }

    internal static (string Host, int Port) ServerAddress(string value)
    {
        if (System.Net.IPAddress.TryParse(value, out var ip)) return (ip.ToString(), 27015);
        if (value.Any(char.IsWhiteSpace) || value.IndexOfAny(['/', '\\', '@', '#', '?', '%']) >= 0 || value.EndsWith(':') ||
            !Uri.TryCreate("udp://" + value, UriKind.Absolute, out var uri) || uri.Port == 0 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            throw new ArgumentException("Invalid endpoint. Expected host or host:port.");
        return (uri.IdnHost, uri.Port < 0 ? 27015 : uri.Port);
    }

    internal static ushort[]? EntityIds(JsonElement a) => a.TryGetProperty("id", out var id) ? [id.GetUInt16()]
        : a.TryGetProperty("ids", out var ids) ? ids.EnumerateArray().Select(e => e.GetUInt16()).ToArray() : null;

    private static void ValidateValue(JsonElement v, JsonElement spec, string key)
    {
        if (!spec.TryGetProperty("type", out var type)) return;
        bool valid = type.GetString() switch
        {
            "boolean" => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "string" => v.ValueKind == JsonValueKind.String &&
                (spec.TryGetProperty("minLength", out var minLen) && minLen.GetInt32() == 0 || !string.IsNullOrWhiteSpace(v.GetString())),
            "array" => v.ValueKind == JsonValueKind.Array && v.GetArrayLength() >= spec.GetProperty("minItems").GetInt32() &&
                (!spec.TryGetProperty("maxItems", out var maxItems) || v.GetArrayLength() <= maxItems.GetInt32()),
            "object" => v.ValueKind == JsonValueKind.Object,
            "integer" => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out _),
            "number" => v.ValueKind == JsonValueKind.Number && double.IsFinite(v.GetDouble()),
            _ => false
        };
        if (!valid || (spec.TryGetProperty("enum", out var options) && !options.EnumerateArray().Any(o => o.ValueEquals(v.GetString()))) ||
            (spec.TryGetProperty("minimum", out var min) && v.GetDouble() < min.GetDouble()) ||
            (spec.TryGetProperty("maximum", out var max) && v.GetDouble() > max.GetDouble())) throw new ArgumentException("Invalid " + key);
        if (v.ValueKind == JsonValueKind.Array)
            foreach (var element in v.EnumerateArray()) ValidateValue(element, spec.GetProperty("items"), key);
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
