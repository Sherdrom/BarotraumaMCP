using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Buffers.Binary;
using System.IO.Compression;

namespace Smoke;

internal sealed partial class HostClient : IDisposable
{
    private readonly Process process;
    private readonly Task<string> errors;
    private int sequence;

    internal HostClient(string host, string scratch, int port, int? serverPort = null, bool isolate = false)
    {
        string sdk = typeof(HostClient).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(m => m.Key == "SdkHost").Value!;
        var start = new ProcessStartInfo(sdk) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.Environment["PATH"] = Path.GetDirectoryName(sdk) + Path.PathSeparator + start.Environment["PATH"];
        if (isolate && OperatingSystem.IsMacOS())
        {
            start.FileName = "/usr/bin/sandbox-exec";
            start.ArgumentList.Add("-p");
            string path = scratch.Replace("\\", "\\\\").Replace("\"", "\\\"");
            start.ArgumentList.Add($"(version 1)(allow default)(deny file-write*)(allow file-write* (subpath \"{path}\") (subpath \"/dev\") (subpath \"/private/tmp\"))");
            start.ArgumentList.Add(sdk);
        }
        start.ArgumentList.Add(host);
        start.Environment["BAROTRAUMA_GAME_DIR"] = scratch;
        start.Environment["BAROTRAUMA_MCP_URL"] = $"http://127.0.0.1:{port}";
        if (serverPort is { } server)
        {
            start.Environment["BAROTRAUMA_MCP_SERVER_URL"] = $"http://127.0.0.1:{server}";
            start.Environment["BAROTRAUMA_MCP_SERVER_PORT"] = server.ToString();
            start.Environment["HOME"] = scratch;
            start.Environment["XDG_DATA_HOME"] = scratch;
            start.Environment["XDG_CONFIG_HOME"] = scratch;
            start.Environment["TMPDIR"] = scratch;
            start.Environment["DOTNET_EnableDiagnostics"] = "0";
            start.Environment["NUGET_PACKAGES"] = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        }
        process = Process.Start(start)!;
        errors = process.StandardError.ReadToEndAsync();
    }

    private async Task Send(object packet)
    {
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(packet));
        await process.StandardInput.FlushAsync();
    }
    private async Task<JsonElement> Rpc(string method, object p)
    {
        int id = ++sequence;
        await Send(new { jsonrpc = "2.0", id, method, @params = p });
        string? line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(135));
        if (OnConfirmation != null && line != null)
        {
            var packet = JsonSerializer.Deserialize<JsonElement>(line);
            if (packet.TryGetProperty("method", out var requestMethod) && requestMethod.ValueEquals("elicitation/create"))
            {
                await OnConfirmation(packet);
                line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        if (line == null) throw new Exception("Host exited: " + await errors);
        var result = JsonSerializer.Deserialize<JsonElement>(line);
        if (result.GetProperty("id").GetInt32() != id || result.GetProperty("jsonrpc").GetString() != "2.0" || !result.TryGetProperty("result", out var value))
            throw new Exception(line);
        return value;
    }

    internal async Task Handshake(string version, object? capabilities = null)
    {
        var init = await Rpc("initialize", new { protocolVersion = version, capabilities = capabilities ?? new { }, clientInfo = new { name = "smoke", version = "1" } });
        Program.Check(init.GetProperty("protocolVersion").GetString() == version, "stdio handshake " + version);
        await Send(new { jsonrpc = "2.0", method = "notifications/initialized" });
        await Rpc("ping", new { });
    }

    internal async Task CheckCatalog()
    {
        var list = await Rpc("tools/list", new { });
        var names = list.GetProperty("tools").EnumerateArray().Select(x => x.GetProperty("name").GetString()).Order().ToArray();
        const string expected = "game_status launch_game stop_game read_crash_logs build_mod reload_mod get_console_logs list_mods list_harmony_patches inspect_prefab inspect_entity set_component_field capture_screenshot inspect_ui start_sub_test end_round run_console_command spawn_item spawn_character set_character_state set_hull_state cleanup_entities plugin_unload plugin_load";
        const string phaseTwo = "pause_game step_frames control_character get_perf_stats combat_metrics interact_ui";
        Program.Check(names.SequenceEqual((expected + " " + phaseTwo + " multiplayer diff_entity diagnose_unload network_metrics profile_runtime approve_dlls").Split(' ').Order()), "all 36 dev tool schemas advertised");
        Program.Check(list.GetProperty("tools").EnumerateArray().All(t =>
        {
            var schema = t.GetProperty("inputSchema");
            return !schema.TryGetProperty("oneOf", out _) && !schema.TryGetProperty("allOf", out _);
        }), "advertised tool schemas stay flat without top-level oneOf/allOf");
        JsonElement Properties(string tool) => list.GetProperty("tools").EnumerateArray().Single(t => t.GetProperty("name").ValueEquals(tool))
            .GetProperty("inputSchema").GetProperty("properties");
        static bool Choices(JsonElement p, string key, params string[] choices) =>
            p.GetProperty(key).GetProperty("enum").EnumerateArray().Select(e => e.GetString()).SequenceEqual(choices);
        static bool Range(JsonElement p, string key, string type, int min, int max)
        {
            var field = p.GetProperty(key);
            return field.GetProperty("type").ValueEquals(type) && field.GetProperty("minimum").GetInt32() == min && field.GetProperty("maximum").GetInt32() == max;
        }
        var hull = Properties("set_hull_state");
        var diagnose = Properties("diagnose_unload");
        Program.Check(diagnose.GetProperty("mod").GetProperty("minLength").GetInt32() == 1 &&
            diagnose.GetProperty("force_gc").GetProperty("type").ValueEquals("boolean") &&
            diagnose.GetProperty("force_gc").GetProperty("default").GetBoolean(), "unload diagnosis filter and forced GC default");
        await Fails("diagnose_unload", new { mod = " " }, "mod");
        await Fails("diagnose_unload", new { force_gc = 1 }, "force_gc");
        await Fails("diagnose_unload", new { unknown = true }, "Unknown argument");
        Program.Check(Range(hull, "hullId", "integer", 0, 65535) && Range(hull, "characterId", "integer", 0, 65535) &&
            Range(hull, "water_percent", "number", 0, 100) && Range(hull, "oxygen_percent", "number", 0, 100) &&
            Range(hull, "fire_size", "number", 10, 200) && Choices(hull, "fire", "ignite", "extinguish") &&
            hull.GetProperty("breach").GetProperty("type").ValueEquals("boolean"), "hull schema exposes native state controls and bounds");
        Program.Check(Choices(Properties("inspect_entity"), "detail", "summary", "full") &&
            Choices(Properties("inspect_prefab"), "category", "item", "character", "affliction", "talent", "structure", "job", "submarine", "event") &&
            Properties("inspect_prefab").GetProperty("include_xml").GetProperty("type").ValueEquals("boolean") &&
            Choices(Properties("start_sub_test"), "mode", "test", "sandbox", "mission") &&
            Properties("start_sub_test").GetProperty("sub_path").GetProperty("minLength").GetInt32() == 1 &&
            Properties("start_sub_test").GetProperty("refresh").GetProperty("type").ValueEquals("boolean") &&
            Properties("start_sub_test").GetProperty("end_round_first").GetProperty("type").ValueEquals("boolean") &&
            Properties("start_sub_test").GetProperty("level_seed").GetProperty("minLength").GetInt32() == 1 &&
            Properties("get_console_logs").GetProperty("query").GetProperty("minLength").GetInt32() == 1,
            "inspection, log search and round parameters are present in the public schemas");
        foreach (var tool in list.GetProperty("tools").EnumerateArray())
        {
            if (tool.GetProperty("name").GetString() is "build_mod" or "approve_dlls" or "diff_entity")
            {
                Program.Check(!tool.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("target", out _), tool.GetProperty("name") + " has no target");
                continue;
            }
            var targets = tool.GetProperty("inputSchema").GetProperty("properties").GetProperty("target").GetProperty("enum");
            string[] expectedTargets = tool.GetProperty("name").ValueEquals("spawn_item")
                ? ["client", "server", "world", "player_hand", "player_inventory"] : ["client", "server"];
            Program.Check(targets.EnumerateArray().Select(v => v.GetString()).SequenceEqual(expectedTargets), tool.GetProperty("name") + " target schema");
        }
        await Fails("diff_entity", new { id = 1, target = "server" }, "target");
        Program.Check(Choices(Properties("approve_dlls"), "action", "check", "request"), "deployed DLL check and request actions");
        await Fails("approve_dlls", new { action = "request", target = "server" }, "target");
        await Fails("approve_dlls", new { action = "request", approved = true }, "approved");
        await Fails("approve_dlls", new { action = "request", path = "/custom.dll" }, "path");
        await Fails("approve_dlls", new { action = "always" }, "action");
        await Fails("diff_entity", new { id = 1, ids = new[] { 1 } }, "combination");
        var scan = Properties("diff_entity");
        var network = Properties("network_metrics");
        Program.Check(Choices(scan, "scope", "all", "characters", "items", "hulls") && scan.GetProperty("scope").GetProperty("default").ValueEquals("all") &&
            Range(scan, "limit", "integer", 1, 100) && scan.GetProperty("limit").GetProperty("default").GetInt32() == 20 &&
            Range(scan, "position_tolerance", "number", 0, 1000) && Choices(network, "action", "start", "read", "stop") &&
            Range(network, "limit", "integer", 1, 50) && network.GetProperty("limit").GetProperty("default").GetInt32() == 20, "network sampling and map scan schemas");
        foreach (var args in new object[] { new { id = 1, scope = "all" }, new { ids = new[] { 1 }, scope = "items" },
            new { id = 1, limit = 1 }, new { ids = new[] { 1 }, limit = 1 } }) await Fails("diff_entity", args, "combination");
        await Fails("diff_entity", new { scope = "character" }, "scope");
        foreach (var limit in new[] { 0, 101 }) await Fails("diff_entity", new { limit }, "limit");
        await Fails("diff_entity", new { position_tolerance = -1 }, "position_tolerance");
        await Fails("network_metrics", new { }, "Missing action");
        await Fails("network_metrics", new { action = "reset" }, "action");
        await Fails("network_metrics", new { action = "read", reset = 1 }, "reset");
        foreach (var limit in new[] { 0.0, 1.5, 51.0 }) await Fails("network_metrics", new { action = "read", limit }, "limit");
        var profile = Properties("profile_runtime");
        Program.Check(Choices(profile, "action", "start", "read", "stop") && Range(profile, "max_methods", "integer", 1, 64) &&
            profile.GetProperty("max_methods").GetProperty("default").GetInt32() == 32 && profile.GetProperty("include_phases").GetProperty("default").GetBoolean() &&
            Range(profile, "limit", "integer", 1, 50) && profile.GetProperty("limit").GetProperty("default").GetInt32() == 20, "runtime profiler schema and defaults");
        await Fails("profile_runtime", new { }, "Missing action");
        await Fails("profile_runtime", new { action = "pause" }, "action");
        await Fails("profile_runtime", new { action = "start", owner = " " }, "owner");
        await Fails("profile_runtime", new { action = "start", include_phases = 1 }, "include_phases");
        await Fails("profile_runtime", new { action = "read", reset = "true" }, "reset");
        foreach (string action in new[] { "read", "stop" })
        {
            await Fails("profile_runtime", new { action, owner = "fixture" }, "combination");
            await Fails("profile_runtime", new { action, include_phases = false }, "combination");
            await Fails("profile_runtime", new { action, max_methods = 1 }, "combination");
        }
        foreach (var max_methods in new[] { 0.0, 1.5, 65.0 }) await Fails("profile_runtime", new { action = "start", max_methods }, "max_methods");
        foreach (var limit in new[] { 0.0, 1.5, 51.0 }) await Fails("profile_runtime", new { action = "read", limit }, "limit");
        await Fails("diff_entity", new { ids = Array.Empty<int>() }, "ids");
        await Fails("diff_entity", new { ids = new int[21] }, "ids");
        await Fails("diff_entity", new { id = 65536 }, "id");
        await Fails("diff_entity", new { id = 0, position_tolerance = 1001 }, "position_tolerance");
        foreach (string action in new[] { "connect", "disconnect" })
            await Fails("multiplayer", new { target = "server", action }, "409");
        await Fails("multiplayer", new { action = "clients", password = "x" }, "combination");
        await Fails("multiplayer", new { action = "disconnect", name = "x" }, "combination");
        await Fails("multiplayer", new { action = "connect", endpoint = "host:bad" }, "endpoint");
        await Fails("multiplayer", new { action = "connect", wait_connected_seconds = 31 }, "wait_connected_seconds");
        await Fails("game_status", new { target = "invalid" }, "target");
        await Fails("spawn_item", new { identifier = "batterycell", target = "server", containerEntityId = 1, placement = "world" }, "destination");
        await Fails("spawn_item", new { identifier = "batterycell", target = "server", containerEntityId = 1, characterId = 2 }, "destination");
        await Fails("spawn_item", new { identifier = "batterycell", target = "server", characterId = 2, x = 0, y = 0 }, "destination");
        await Fails("spawn_character", new { species = "human", target = "server", characterId = 2, x = 0, y = 0 }, "characterId");
        await Fails("set_character_state", new { characterId = 1, heal_all = false }, "Supply");
        await Fails("set_character_state", new { afflictions = new[] { new { identifier = "burn", strength = -1 } } }, "strength");
        await Fails("set_hull_state", new { }, "Supply");
        await Fails("set_hull_state", new { breach = false, hullId = 0 }, "Supply");
        await Fails("set_hull_state", new { hullId = 1, characterId = 2, breach = true }, "Choose");
        await Fails("set_hull_state", new { hullId = -1, breach = true }, "hullId");
        await Fails("set_hull_state", new { characterId = 65536, breach = true }, "characterId");
        await Fails("set_hull_state", new { water_percent = -0.1 }, "water_percent");
        await Fails("set_hull_state", new { oxygen_percent = 100.1 }, "oxygen_percent");
        await Fails("set_hull_state", new { breach = 1 }, "breach");
        await Fails("set_hull_state", new { fire = "burn" }, "fire");
        await Fails("set_hull_state", new { fire_size = 50, water_percent = 10 }, "requires");
        await Fails("set_hull_state", new { fire_size = 50, fire = "extinguish" }, "requires");
        foreach (double size in new[] { 9.9, 200.1 })
            await Fails("set_hull_state", new { fire_size = size, fire = "ignite" }, "fire_size");
        await Fails("set_hull_state", new { characterId = 65535, water_percent = 0, oxygen_percent = 100, fire = "ignite", fire_size = 200 }, "offline");
        await Fails("inspect_entity", new { id = 1, detail = "unknown" }, "detail");
        await Fails("inspect_prefab", new { category = "world", identifier = "x" }, "category");
        await Fails("inspect_prefab", new { category = "job", identifier = "x", include_xml = 1 }, "include_xml");
        await Fails("get_console_logs", new { query = "  " }, "query");
        await Fails("start_sub_test", new { mode = "campaign" }, "mode");
        await Fails("start_sub_test", new { level_seed = "" }, "level_seed");
        await Fails("start_sub_test", new { submarine = "Dugong", sub_path = "Submarines/test.sub" }, "either");
        await Fails("start_sub_test", new { sub_path = "Submarines/test.xml" }, ".sub");
        await Fails("start_sub_test", new { refresh = 1 }, "refresh");
        await Fails("start_sub_test", new { end_round_first = "true" }, "end_round_first");
        await Fails("cleanup_entities", new { ids = new[] { -1 } }, "ids");
        await Fails("cleanup_entities", new { remove_dead = false }, "Supply");
        foreach (string name in phaseTwo.Split(' ')) await Fails(name, new { unknown = 0 }, name is "pause_game" or "combat_metrics" or "control_character" or "interact_ui" ? "Missing" : "Unknown");
        await Fails("pause_game", new { paused = 1 }, "paused");
        await Fails("step_frames", new { frames = 61 }, "frames");
        await Fails("step_frames", new { frames = 0 }, "frames");
        await Fails("control_character", new { action = "aim", aim = new { x = 1 } }, "Missing y");
        await Fails("control_character", new { action = "aim" }, "combination");
        await Fails("control_character", new { action = "shoot", aim = new { x = 1, y = 2 }, targetEntityId = 2 }, "Conflicting");
        await Fails("control_character", new { action = "shoot", shots = 1, duration_ms = 25 }, "Conflicting");
        await Fails("control_character", new { action = "shoot", duration_ms = 15 }, "duration_ms");
        await Fails("control_character", new { action = "shoot", duration_ms = 5001 }, "duration_ms");
        await Fails("control_character", new { action = "reload", shots = 2 }, "combination");
        await Fails("control_character", new { action = "select_slot" }, "combination");
        await Fails("control_character", new { action = "select_slot", slot = 12 }, "slot");
        await Fails("interact_ui", new { action = "click", nodeId = 1, query = "GUIButton" }, "combination");
        await Fails("interact_ui", new { action = "set_text", nodeId = 1 }, "combination");
        await Fails("interact_ui", new { action = "set_text", text = "127.0.0.1" }, "combination");
        await Fails("interact_ui", new { action = "click", nodeId = 1, submit = true }, "combination");
        await Fails("interact_ui", new { action = "select", nodeId = 1, index = 0, option = "x" }, "combination");
        await Fails("interact_ui", new { action = "select", nodeId = 1, option = "" }, "option");
        await Fails("interact_ui", new { action = "select", query = "list", index = -1 }, "index");
        await Fails("interact_ui", new { action = "scroll", nodeId = 1, value = 1.001 }, "value");
        await Fails("control_character", new { action = "move" }, "combination");
        await Fails("control_character", new { action = "move", direction = "diagonal" }, "direction");
        await Fails("control_character", new { action = "use", mode = "click" }, "mode");
        await Fails("control_character", new { action = "drop", slot = 0, itemId = 1 }, "Conflicting");
        await Fails("spawn_item", new { identifier = "idcard", target = "card" }, "target");
        await Fails("capture_screenshot", new { nodeId = 1, crop = new { } }, "combination");
        await Fails("capture_screenshot", new { entityId = 1, nodeId = 1 }, "combination");
        await Fails("capture_screenshot", new { entityId = 1, padding = 0 }, "combination");
        await Fails("capture_screenshot", new { zoom = 1 }, "combination");
        await Fails("capture_screenshot", new { nodeId = 1, padding = 201 }, "padding");
        await Fails("capture_screenshot", new { entityId = 1, zoom = 4.01 }, "zoom");
        await Fails("combat_metrics", new { action = "bad" }, "action");
    }

    internal static async Task CheckTwoPeers(string host, string scratch)
    {
        static HttpListener Listen(out int port)
        {
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            return listener;
        }
        static async Task Reply(HttpListenerContext ctx, object data, int status = 200)
        {
            using var response = ctx.Response;
            response.StatusCode = status;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes);
        }
        static Task<HttpListenerContext> Next(HttpListener listener) => listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(6));
        using var client = Listen(out int cp);
        using var server = Listen(out int sp);
        using var rpc = new HostClient(host, scratch, cp, sp);
        await rpc.Handshake("2025-11-25");
        async Task<JsonElement> Compare(object args, object left, object right, string? scope = null)
        {
            var call = rpc.Value("diff_entity", args);
            // Neither endpoint gets a response until both requests have arrived.
            var pair = await Task.WhenAll(Next(server), Next(client));
            async Task ReplyPeer(HttpListenerContext ctx, object snapshots)
            {
                Program.Check(ctx.Request.RawUrl == "/tools/diff_entity", "concurrent snapshot route");
                var query = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.InputStream);
                if (scope != null)
                {
                    string? requested = query.GetProperty("scope").GetString();
                    Program.Check(query.EnumerateObject().Count() == 1 && requested == scope, "scope reaches peer without result limit");
                    if (requested != "all")
                    {
                        string type = requested switch { "characters" => "Character", "items" => "Item", "hulls" => "Hull", _ => throw new Exception("scope") };
                        snapshots = JsonSerializer.SerializeToElement(snapshots).EnumerateArray().Where(r => r.GetProperty("type").ValueEquals(type)).ToArray();
                    }
                }
                else Program.Check(query.EnumerateObject().Single().Name == "ids", "legacy snapshot request uses ids");
                await Reply(ctx, snapshots);
            }
            await Task.WhenAll(ReplyPeer(pair[0], left), ReplyPeer(pair[1], right));
            return await call;
        }
        object Item(int id, float x = 0, float y = 0, float condition = 10, bool open = false) =>
            new { id, type = "Item", identifier = "door", position = new { x, y }, condition, components = new[] { new { type = "Door", open } } };
        var item = Item(1);
        var same = await Compare(new { id = 1 }, new[] { item }, new[] { item });
        Program.Check(same.GetProperty("inSync").GetBoolean() && same.GetProperty("results")[0].GetProperty("diffs").GetArrayLength() == 0,
            "identical snapshots are in sync");
        var edge = await Compare(new { id = 1 }, new[] { item }, new[] { Item(1, 3, 4, 10.0001f) });
        Program.Check(edge.GetProperty("inSync").GetBoolean() && edge.GetProperty("results")[0].GetProperty("positionDelta").GetDouble() == 5,
            "inclusive default Euclidean tolerance and scalar noise");
        object Actor(int hand, float burn) => new { id = 2, position = new { x = 0, y = 0 }, heldItems = new[] { hand }, afflictions = new { burn } };
        var report = await Compare(new { ids = new[] { 1, 2, 3, 4, 5 }, position_tolerance = 4.99 },
            new[] { item, Actor(1, 10), Item(3) }, new[] { Item(1, 3, 4, 7, true), Actor(4, 8), Item(4) });
        var rows = report.GetProperty("results");
        var diffs = rows[0].GetProperty("diffs").EnumerateArray().ToDictionary(d => d.GetProperty("field").GetString()!);
        Program.Check(!report.GetProperty("inSync").GetBoolean() && diffs.Count == 3 && diffs.ContainsKey("position") &&
            diffs["condition"].GetProperty("server").GetDouble() == 10 && diffs["condition"].GetProperty("client").GetDouble() == 7 &&
            diffs["components[0].open"].GetProperty("client").GetBoolean() && rows[0].GetProperty("missingOn").ValueKind == JsonValueKind.Null,
            "position, condition and native component delta include both values");
        Program.Check(rows[1].GetProperty("diffs").EnumerateArray().Select(d => d.GetProperty("field").GetString()).ToHashSet()
            .SetEquals(["afflictions.burn", "heldItems"]), "character affliction and held item deltas");
        Program.Check(rows.EnumerateArray().Skip(2).Select(r => r.GetProperty("missingOn").GetString()).SequenceEqual(["client", "server", "both"]) &&
            rows.EnumerateArray().Skip(2).All(r => !r.GetProperty("inSync").GetBoolean() && r.GetProperty("positionDelta").ValueKind == JsonValueKind.Null),
            "one-sided and two-sided missing snapshots");

        Program.Check(report.EnumerateObject().Select(p => p.Name).SequenceEqual(["inSync", "results"]) &&
            rows[0].EnumerateObject().Select(p => p.Name).SequenceEqual(["id", "inSync", "missingOn", "positionDelta", "diffs"]) &&
            same.EnumerateObject().Select(p => p.Name).SequenceEqual(["inSync", "results"]), "legacy id and ids response shape");
        var repeated = await Compare(new { ids = new[] { 2, 1, 2 } }, new[] { item }, new[] { item });
        Program.Check(repeated.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("id").GetInt32()).SequenceEqual([2, 1, 2]),
            "legacy duplicate ids preserve caller order");
        object[] left = [Item(12), Item(4), Item(9), Item(6), Item(7), Item(2), Item(8)];
        object[] right = [Item(1), Item(4, 5), Item(9, 8), Item(6, 6, condition: 7), Item(7, 8), Item(2, 9), Item(8)];
        async Task<JsonElement> Scan(int limit) => await Compare(new { scope = "items", limit }, left, right, "items");
        var full = await Scan(100);
        var found = full.GetProperty("results").EnumerateArray().ToArray();
        Program.Check(!full.GetProperty("inSync").GetBoolean() && full.GetProperty("scope").ValueEquals("items") &&
            full.GetProperty("scanned").GetProperty("union").GetInt32() == 8 && full.GetProperty("scanned").GetProperty("client").GetInt32() == 7 &&
            full.GetProperty("scanned").GetProperty("server").GetInt32() == 7 && full.GetProperty("desyncCount").GetInt32() == 6 &&
            !full.GetProperty("truncated").GetBoolean() && found.Select(r => r.GetProperty("id").GetInt32()).SequenceEqual([1, 12, 6, 2, 7, 9]),
            "scan counts union, suppresses in-sync rows and sorts by missing side, field count, distance and ID");
        Program.Check(found[0].GetProperty("missingOn").ValueEquals("server") && found[1].GetProperty("missingOn").ValueEquals("client") &&
            found.All(r => r.GetProperty("type").ValueEquals("Item") && r.GetProperty("identifier").ValueEquals("door") && !r.GetProperty("inSync").GetBoolean()) &&
            found[2].GetProperty("diffs").GetArrayLength() == 2 && found[2].GetProperty("positionDelta").GetDouble() == 6,
            "one-sided identities and coordinate/property differences survive scan");
        var character = new { id = 21, type = "Character", identifier = "human", position = new { x = 0, y = 0 } };
        var hullRow = new { id = 22, type = "Hull", identifier = "hull", position = new { x = 0, y = 0 } };
        var scoped = await Compare(new { scope = "characters" }, new object[] { character, item }, new[] { hullRow }, "characters");
        Program.Check(scoped.GetProperty("scanned").GetProperty("union").GetInt32() == 1 && scoped.GetProperty("scanned").GetProperty("client").GetInt32() == 0 &&
            scoped.GetProperty("results")[0].GetProperty("identifier").ValueEquals("human"), "character scope excludes one-sided items and hulls at both peers");
        var cut = await Scan(1);
        Program.Check(cut.GetProperty("truncated").GetBoolean() && cut.GetProperty("results").GetArrayLength() == 1 &&
            cut.GetProperty("results")[0].GetProperty("id").GetInt32() == 1 && cut.GetProperty("desyncCount").GetInt32() == 6, "scan limit applies after ranking");
        var over = Enumerable.Range(1, 21).Select(id => Item(id)).ToArray();
        var defaults = await Compare(new { }, over, Array.Empty<object>(), "all");
        Program.Check(defaults.GetProperty("results").GetArrayLength() == 20 && defaults.GetProperty("truncated").GetBoolean(), "empty arguments scan all with limit 20");
        foreach (var scope in new[] { "characters", "hulls" })
        {
            var empty = await Compare(new { scope, position_tolerance = 0 }, Array.Empty<object>(), Array.Empty<object>(), scope);
            Program.Check(empty.GetProperty("inSync").GetBoolean() && empty.GetProperty("desyncCount").GetInt32() == 0 &&
                empty.GetProperty("results").GetArrayLength() == 0, "empty scoped peers are in sync");
        }

        const string secret = "smoke-only-mp-secret";
        var connect = rpc.Value("multiplayer", new { action = "connect", endpoint = "localhost", password = secret, wait_connected_seconds = 3 });
        var request = await Next(client);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(request.Request.InputStream);
        Program.Check(request.Request.RawUrl == "/tools/multiplayer" && body.GetProperty("password").ValueEquals(secret), "credential delivered to client bridge");
        await Reply(request, new { connected = false, connecting = true, password = secret });
        foreach (bool ready in new[] { false, true })
        {
            var poll = await Next(client);
            Program.Check(poll.Request.RawUrl == "/health" && poll.Request.HttpMethod == "GET", "connect polls client health");
            await Reply(poll, new { connected = ready, connecting = !ready });
        }
        var joined = await connect;
        Program.Check(joined.GetProperty("connected").GetBoolean() && !joined.ToString().Contains(secret), "handshake completed without credential echo");
        var rejected = rpc.Call("multiplayer", new { action = "connect", password = secret });
        await Reply(await Next(client), new { error = secret }, 409);
        var error = await rejected;
        Program.Check(error.GetProperty("isError").GetBoolean() && error.ToString().Contains("409") && !error.ToString().Contains(secret),
            "connect failure omits sensitive response body");
        foreach (bool dropped in new[] { true, false })
        {
            var waiting = rpc.Fails("multiplayer", new { action = "connect", wait_connected_seconds = 1 }, dropped ? "disconnected" : "within 1s");
            await Reply(await Next(client), new { connected = false, connecting = true });
            await Reply(await Next(client), new { connected = false, connecting = !dropped });
            await waiting;
        }

        client.Stop();
        var offline = rpc.Fails("diff_entity", new { id = 1 }, "client: Game plugin offline");
        await Reply(await Next(server), new[] { item });
        await offline;
        client.Start();
        server.Stop();
        offline = rpc.Fails("diff_entity", new { id = 1 }, "server: Game plugin offline");
        // Restart discards the stalled timeout-test request.
        await Reply(await Next(client), new[] { item });
        await offline;
    }

    internal Task<JsonElement> Call(string name, object? args = null) => Rpc("tools/call", new { name, arguments = args ?? new { } });
    internal async Task<JsonElement> Value(string name, object? args = null)
    {
        var result = await Call(name, args);
        string text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        if (result.GetProperty("isError").GetBoolean()) throw new Exception(name + ": " + text);
        return JsonSerializer.Deserialize<JsonElement>(text);
    }
    internal async Task Fails(string name, object args, string reason)
    {
        var result = await Call(name, args);
        Program.Check(result.GetProperty("isError").GetBoolean() &&
            result.GetProperty("content")[0].GetProperty("text").GetString()!.Contains(reason, StringComparison.OrdinalIgnoreCase), name + " rejects " + reason + (result.GetProperty("isError").GetBoolean() ? "" : " (unexpected success)"));
    }
    internal async Task CheckPingDuringCapture()
    {
        int capture = ++sequence, ping = ++sequence;
        await Send(new { jsonrpc = "2.0", id = capture, method = "tools/call", @params = new { name = "capture_screenshot" } });
        await Send(new { jsonrpc = "2.0", id = ping, method = "ping" });
        async Task<JsonElement> Next() => JsonSerializer.Deserialize<JsonElement>(
            await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)) ?? throw new EndOfStreamException());
        var first = await Next();
        Program.Check(first.GetProperty("id").GetInt32() == ping && first.TryGetProperty("result", out _), "stdio ping responds while a game request is pending");
        var other = await Next();
        var result = other.GetProperty("result");
        Program.Check(other.GetProperty("id").GetInt32() == capture && result.GetProperty("isError").GetBoolean() &&
            result.GetProperty("content")[0].GetProperty("text").GetString()!.Contains("504"), "stalled draw expires after three seconds");
    }

    public void Dispose()
    {
        try { process.StandardInput.Close(); } catch (IOException) when (process.HasExited) { }
        if (!process.WaitForExit(3000)) process.Kill(true);
        process.Dispose();
    }
}

internal static class PngCheck
{
    public static void Verify(JsonElement result, string path)
    {
        if (result.GetProperty("isError").GetBoolean()) throw new Exception(result.ToString());
        var blocks = result.GetProperty("content");
        var image = blocks[0];
        Program.Check(image.GetProperty("type").ValueEquals("image") && image.GetProperty("mimeType").ValueEquals("image/png"), "MCP image/png block");
        byte[] png = Convert.FromBase64String(image.GetProperty("data").GetString()!);
        var meta = JsonSerializer.Deserialize<JsonElement>(blocks[1].GetProperty("text").GetString()!);
        Program.Check(meta.GetProperty("width").GetInt32() == 2 && meta.GetProperty("height").GetInt32() == 1 &&
            meta.GetProperty("path").GetString() == path && File.ReadAllBytes(path).SequenceEqual(png), "screenshot dimensions, path and saved bytes");
        Program.Check(png.Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "PNG signature");
        int offset = 8;
        using var data = new MemoryStream();
        foreach (string name in new[] { "IHDR", "IDAT", "IEND" })
        {
            int n = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(offset));
            if (System.Text.Encoding.ASCII.GetString(png, offset + 4, 4) != name) throw new InvalidDataException(name);
            var body = png.AsSpan(offset + 8, n);
            uint crc = uint.MaxValue;
            foreach (byte b in png.AsSpan(offset + 4, n + 4))
            {
                crc ^= b;
                for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0);
            }
            Program.Check(BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset + 8 + n)) == ~crc, name + " CRC");
            if (name == "IHDR") Program.Check(body.SequenceEqual(new byte[] { 0,0,0,2, 0,0,0,1, 8,6,0,0,0 }), "IHDR dimensions and RGBA8");
            if (name == "IDAT") data.Write(body);
            if (name == "IEND" && n != 0) throw new InvalidDataException("nonempty IEND");
            offset += 12 + n;
        }
        data.Position = 0;
        using var z = new ZLibStream(data, CompressionMode.Decompress);
        using var actual = new MemoryStream();
        z.CopyTo(actual);
        Program.Check(offset == png.Length && actual.ToArray().SequenceEqual(new byte[] { 0, 255,0,0,255, 0,0,255,255 }), "ZLib scanline reproduces scaled test pixels, no trailing data");
    }
}
