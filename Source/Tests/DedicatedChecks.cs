extern alias server;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Xml.Linq;
using BarotraumaMCP;
using HarmonyLib;
using Native = server::Barotrauma;

namespace Smoke;

internal static class DedicatedChecks
{
    private static int Port()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    internal static async Task Run(string root, string scratch, string game)
    {
        string host = Path.Combine(root, "MCPHost/BarotraumaMCPHost.dll");
        var env = Environment.GetEnvironmentVariable("BAROTRAUMA_GAME_DIR");
        try
        {
            Environment.SetEnvironmentVariable("BAROTRAUMA_GAME_DIR", scratch);
            foreach (string platform in new[] { "Windows", "Linux", "Mac" })
                foreach (bool server in new[] { false, true })
                {
                    var local = new LocalGame(server, platform);
                    string side = server ? "Server" : "Client";
                    string mod = Path.Combine(scratch, "LocalMods/BarotraumaMCP");
                    Program.Check(local.BinaryName == (server ? "DedicatedServer" : "Barotrauma") + (platform == "Windows" ? ".exe" : "") &&
                        local.PluginPath(mod, side) == Path.Combine(mod, "bin", platform, side, "BarotraumaMCP" + side + ".dll"), platform + " " + side + " binary paths");
                    // Supply an isolated package with just one platform to exercise missing/approval diagnostics.
                    string dir = Directory.CreateDirectory(Path.Combine(scratch, "diagnosis-" + platform)).FullName;
                    Environment.SetEnvironmentVariable("BAROTRAUMA_GAME_DIR", dir);
                    File.Copy(Path.Combine(scratch, "config_player.xml"), Path.Combine(dir, "config_player.xml"), true);
                    string dll = local.PluginPath(Path.Combine(dir, "LocalMods/BarotraumaMCP"), side);
                    Program.Check(local.DiagnoseOffline(true, new IOException()).Status == "Missing", platform + " " + side + " missing binary");
                    Directory.CreateDirectory(Path.GetDirectoryName(dll)!);
                    File.WriteAllText(dll, "fixture");
                    Program.Check(local.DiagnoseOffline(true, new IOException()).Status == (server ? "Enabled" : "New"), platform + " " + side + " approval diagnostics");
                }
        }
        finally { Environment.SetEnvironmentVariable("BAROTRAUMA_GAME_DIR", env); }

        int port = Port();
        Environment.SetEnvironmentVariable("BAROTRAUMA_MCP_SERVER_PORT", port.ToString());
        using (var rpc = new HostClient(host, scratch, Port(), port))
        {
            await rpc.Handshake("2025-11-25");
            var path = Path.Combine(scratch, "LocalMods/BarotraumaMCP/filelist.xml");
            var package = new Native.RegularPackage(XDocument.Load(path), path);
            var file = package.Files.OfType<Native.PluginInfoFile>().Single();
            for (int cycle = 1; cycle <= 2; cycle++)
            {
                var weak = NativeCycle(file, rpc);
                for (int i = 0; weak.IsAlive && i < 60; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    Thread.Sleep(30);
                }
                Program.Check(!weak.IsAlive, $"cycle {cycle}: server PluginLoadContext collected");
            }
        }
        await LiveServer(root, scratch, game, host);
    }

    private static void OtherPrefix() { }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference NativeCycle(Native.PluginInfoFile file, HostClient rpc)
    {
        var method = AccessTools.DeclaredMethod(typeof(Native.GameScreen), "Update");
        var other = new Harmony("smoke.other");
        other.Patch(method, prefix: new HarmonyMethod(typeof(DedicatedChecks), nameof(OtherPrefix)) { priority = 123, before = ["smoke.order"] });
        file.LoadFile();
        try
        {
            file.FinalizeLoad();
            var context = AssemblyLoadContext.All.Single(c => c.Assemblies.Any(a => a.GetName().Name == "BarotraumaMCPServer"));
            var tick = AccessTools.DeclaredMethod(typeof(Native.GameMain).Assembly.GetType("Barotrauma.DebugConsole"), "Update").CreateDelegate<Action>();
            var task = rpc.Value("list_harmony_patches", new { target = "server", conflicts_only = true, query = "smoke.other" });
            while (!task.IsCompleted) { tick(); Thread.Sleep(3); }
            var methods = task.GetAwaiter().GetResult();
            Program.Check(context is server::Barotrauma.Plugins.PluginLoadContext && context.IsCollectible &&
                methods.GetArrayLength() == 1 && methods[0].GetProperty("patches").EnumerateArray().Any(p =>
                    p.GetProperty("kind").ValueEquals("prefix") && p.GetProperty("priority").GetInt32() == 123 &&
                    p.GetProperty("before")[0].ValueEquals("smoke.order") && p.GetProperty("after").GetArrayLength() == 0),
                "server native loader, server route and two-owner Harmony conflict details");
            return new WeakReference(context, true);
        }
        finally { file.UnloadFile(); other.UnpatchSelf(); }
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in new DirectoryInfo(from).EnumerateFileSystemInfos())
        {
            if (f.LinkTarget != null) throw new IOException("Unexpected linked game resource: " + f.FullName);
            string dest = Path.Combine(to, f.Name);
            if (f is DirectoryInfo) CopyTree(f.FullName, dest);
            else File.Copy(f.FullName, dest);
        }
    }

    internal static async Task LiveServer(string root, string scratch, string game, string host)
    {
        string dir = Directory.CreateDirectory(Path.Combine(scratch, "dedicated")).FullName;
        var local = new LocalGame(true);
        foreach (string file in Directory.EnumerateFiles(game))
            if (Path.GetFileName(file) == local.BinaryName || Path.GetExtension(file) is ".dll" or ".so" or ".dylib" ||
                Path.GetFileName(file).StartsWith("DedicatedServer.") && file.EndsWith(".json"))
                File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
        foreach (string folder in new[] { "Content", "Submarines" }) CopyTree(Path.Combine(game, folder), Path.Combine(dir, folder));
        string data = Directory.CreateDirectory(Path.Combine(dir, "Data")).FullName;
        foreach (string file in Directory.EnumerateFiles(Path.Combine(game, "Data")))
            if (!Path.GetFileName(file).Equals("approvedassemblies.xml", StringComparison.OrdinalIgnoreCase)) File.Copy(file, Path.Combine(data, Path.GetFileName(file)));
        string mod = Directory.CreateDirectory(Path.Combine(dir, "LocalMods/BarotraumaMCP")).FullName;
        foreach (string file in new[] { "filelist.xml", "PluginInfo.xml" }) File.Copy(Path.Combine(root, file), Path.Combine(mod, file));
        CopyTree(Path.Combine(root, "bin", Program.Platform), Path.Combine(mod, "bin", Program.Platform));
        string dummy = Directory.CreateDirectory(Path.Combine(dir, "LocalMods/Dummy")).FullName;
        Program.CreateDummy(dummy, game, server: true);
        File.WriteAllText(Path.Combine(dummy, "Talent.xml"),
            "<Talents><Talent identifier='smoketalent'/><Override><Talent identifier='bountyhunter' smoke='active'/></Override></Talents>");
        File.WriteAllText(Path.Combine(dummy, "DamageFixture.cs"), """
            using System.Linq;
            using Barotrauma;
            using Barotrauma.Items.Components;
            using Barotrauma.Plugins;
            public sealed class DamageFixture : IBarotraumaPlugin
            {
                private static System.Threading.Timer retainedTimer;
                private static void RetainedCallback(object state)
                {
                    if (System.IO.File.Exists("release-fixture-timer")) System.Threading.Interlocked.Exchange(ref retainedTimer, null)?.Dispose();
                }
                public void Init()
                {
                    var console = PluginServiceProvider.GetService<IDebugConsole>();
                    console.RegisterCommand("smokeholdtimer", "Keep a timer alive across native unload.", CommandFlags.None, args =>
                        retainedTimer = new System.Threading.Timer(RetainedCallback, null, 40, 40));
                    console.RegisterCommand("smokeai", "Read fixture NPC AI state.", CommandFlags.None, args =>
                        console.AddWarning("AI enabled=" + ((Character)Entity.FindEntityByID(ushort.Parse(args[0]))).AIController.Enabled));
                    console.RegisterCommand("smokeroundtimer", "Read the native round-end timer.", CommandFlags.None, args =>
                        console.AddWarning("round timer=" + GameMain.Server.EndRoundTimer));
                    console.RegisterCommand("smokescene", "Read the loaded level and a main submarine hull.", CommandFlags.None, args =>
                        console.AddWarning("scene " + GameMain.GameSession.GameMode.GetType().Name + " " + Level.Loaded.Seed + " " +
                            Hull.HullList.First(h => h.Submarine == Submarine.MainSub).ID));
                    console.RegisterCommand("smokebreach", "Check native wall damage and linked gap.", CommandFlags.None, args =>
                    {
                        var wall = (Structure)Entity.FindEntityByID(ushort.Parse(args[0]));
                        var hull = (Hull)Entity.FindEntityByID(ushort.Parse(args[1]));
                        console.AddWarning("breached=" + wall.Sections.Any(s => s.damage == wall.MaxHealth && s.gap is { Open: > 0 } && hull.ConnectedGaps.Contains(s.gap)));
                    });
                    console.RegisterCommand("smokedamage", "Prepare the isolated repair fixture.", CommandFlags.None, args =>
                    {
                        var sub = Submarine.MainSub;
                        var wall = Structure.WallList.First(w => w.Submarine == sub && w.HasBody && w.SectionCount > 0);
                        wall.SetDamage(0, 10);
                        var device = Item.ItemList.First(i => i.Submarine == sub && i.GetComponent<Repairable>() != null);
                        device.Condition = device.MaxCondition / 2;
                        var room = Hull.HullList.First(h => h.Submarine == sub);
                        room.WaterVolume = room.Volume / 2;
                        ((Character)Entity.FindEntityByID(ushort.Parse(args[0]))).Kill(CauseOfDeathType.Unknown, null);
                    });
                }
                public void OnContentLoaded() { }
                public void Dispose() { }
            }
            """);
        using (var builder = new HostClient(host, dir, Port()))
        {
            await builder.Handshake("2025-11-25");
            await builder.Value("build_mod", new { mod = "Dummy" });
        }
        new XElement("config", new XAttribute("savepath", dir), new XAttribute("splashscreensenabled", false),
            new XElement("contentpackages", new XElement("corepackage", new XAttribute("name", "Vanilla")),
                new XElement("regularpackages", new XElement("package", new XAttribute("name", "BarotraumaMCP")),
                    new XElement("package", new XAttribute("name", "Dummy"))))).Save(Path.Combine(dir, "config_player.xml"));
        using var gamePort = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var queryPort = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        new XElement("serversettings", new XAttribute("servername", "MCP smoke"), new XAttribute("password", Guid.NewGuid()),
            new XAttribute("port", ((IPEndPoint)gamePort.Client.LocalEndPoint!).Port), new XAttribute("queryport", ((IPEndPoint)queryPort.Client.LocalEndPoint!).Port),
            new XAttribute("ispublic", false), new XAttribute("enableupnp", false), new XAttribute("autorestart", false)).Save(Path.Combine(dir, "serversettings.xml"));
        gamePort.Close();
        queryPort.Close();

        int port = Port();
        using var rpc = new HostClient(host, dir, Port(), port, isolate: true);
        await rpc.Handshake("2025-11-25");
        var server = new { target = "server" };
        try
        {
            await rpc.Value("launch_game", new { target = "server", wait_ready_seconds = 45 });
            var status = await rpc.Value("game_status", server);
            Program.Check(status.GetProperty("running").GetBoolean() && status.GetProperty("online").GetBoolean() &&
                status.GetProperty("pids")[0].GetInt32() == status.GetProperty("health").GetProperty("pid").GetInt32(), "live DedicatedServer healthy, matching executable PID");
            Program.Check(!(await rpc.Value("game_status")).GetProperty("online").GetBoolean(), "client/server endpoints isolated");
            var logs = await rpc.Value("get_console_logs", new { target = "server", limit = 200 });
            Program.Check(logs.ToString().Contains("dummy-v1") && logs.ToString().Contains("Starting the server"), "dedicated startup log backfill");
            var mods = await rpc.Value("list_mods", server);
            Program.Check(mods.ToString().Contains("BarotraumaMCPServer"), "dedicated enabled plugin registry");
            var survivors = await rpc.Value("diagnose_unload", server);
            Program.Check(mods.GetProperty("unloadingContexts").GetArrayLength() == 0 &&
                survivors.GetProperty("contexts").GetArrayLength() == 0 && survivors.GetProperty("gcForced").GetBoolean() &&
                survivors.GetProperty("pid").GetInt32() == status.GetProperty("health").GetProperty("pid").GetInt32(),
                "live DedicatedServer lists and diagnoses unloading contexts in its own PID");
            var preflight = await rpc.Value("diagnose_unload", new { target = "server", mod = "dummy", force_gc = false });
            var loaded = preflight.GetProperty("contexts").EnumerateArray().Single();
            Program.Check(loaded.GetProperty("state").ValueEquals("loaded") && !preflight.GetProperty("gcForced").GetBoolean() &&
                UnloadChecks.Has(loaded, "native", "Barotrauma.", "Dummy.Tick") &&
                UnloadChecks.Has(loaded, "console", "DebugConsole.Commands[", "DamageFixture"),
                "live DedicatedServer preflight identifies native hooks and wrapped console command callbacks");
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            await rpc.Value("run_console_command", new { target = "server", command = "smokeholdtimer" });
            using var leak = await http.PostAsJsonAsync($"http://127.0.0.1:{port}/tools/plugin_unload", new { mod = "Dummy" });
            var failure = await leak.Content.ReadFromJsonAsync<JsonElement>();
            Program.Check(leak.StatusCode == HttpStatusCode.ServiceUnavailable && !failure.GetProperty("contextCollected").GetBoolean() &&
                UnloadChecks.Has(failure.GetProperty("diagnostics").GetProperty("contexts")[0], "dotnet", "TimerQueue", "DamageFixture.RetainedCallback"),
                "live plugin_unload returns 503 and the retaining timer callback");
            var zombie = (await rpc.Value("list_mods", server)).GetProperty("unloadingContexts").EnumerateArray().Single();
            Program.Check(zombie.GetProperty("trackedByLoader").GetBoolean() && zombie.GetProperty("assemblies")[0].ValueEquals("Dummy"),
                "live DedicatedServer lists the detached fixture by assembly");
            File.WriteAllText(Path.Combine(dir, "release-fixture-timer"), "");
            var clock = Stopwatch.StartNew();
            do
            {
                await Task.Delay(50);
                survivors = await rpc.Value("diagnose_unload", server);
            } while (survivors.GetProperty("contexts").GetArrayLength() > 0 && clock.Elapsed.TotalSeconds < 5);
            Program.Check(survivors.GetProperty("contexts").GetArrayLength() == 0, "live DedicatedServer collects the released fixture");
            await rpc.Value("plugin_load", new { target = "server", mod = "Dummy" });
            string source = Path.Combine(dummy, "Dummy.cs");
            File.WriteAllText(source, File.ReadAllText(source).Replace("v1", "v2"));
            var reload = await rpc.Value("reload_mod", new { target = "server", mod = "Dummy" });
            Program.Check(reload.GetProperty("unloaded").GetProperty("contextCollected").GetBoolean() && reload.GetProperty("build").GetProperty("exitCode").GetInt32() == 0 &&
                reload.GetProperty("loaded").ToString().Contains("dummy-v2"), "dedicated dummy recompiled, hot reloaded and executed v2");
            await rpc.Fails("capture_screenshot", server, "409");
            await rpc.Fails("inspect_ui", server, "409");
            await rpc.Fails("interact_ui", new { action = "click", target = "server", nodeId = 1 }, "409");
            await rpc.Fails("interact_ui", new { action = "set_text", target = "server", nodeId = 1, text = "127.0.0.1" }, "409");
            await rpc.Fails("control_character", new { target = "server", action = "clear" }, "running server round");
            using var response = await http.PostAsync($"http://127.0.0.1:{port}/tools/capture_screenshot", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
            Program.Check(response.StatusCode == HttpStatusCode.Conflict, "dedicated native HTTP rejects screenshot without waiting for a frame");
            foreach (string action in new[] { "connect", "disconnect" })
            {
                using var refusal = await http.PostAsJsonAsync($"http://127.0.0.1:{port}/tools/multiplayer", new { action });
                Program.Check(refusal.StatusCode == HttpStatusCode.Conflict, "native dedicated rejects " + action);
            }
            await Round(rpc, http, port, dir, game);
            await rpc.Value("stop_game", server);
            status = await rpc.Value("game_status", server);
            Program.Check(!status.GetProperty("running").GetBoolean() && !status.GetProperty("online").GetBoolean(), "dedicated native quit, process exited and listener closed");
        }
        catch
        {
            var crash = await rpc.Value("read_crash_logs", server);
            Console.Error.WriteLine("Dedicated crash reports: " + crash);
            var status = await rpc.Value("game_status", server);
            if (status.GetProperty("online").GetBoolean()) Console.Error.WriteLine(await rpc.Value("get_console_logs", new { target = "server", limit = 30 }));
            throw;
        }
        finally
        {
            // The fixture owns only processes whose executable is inside its unique temporary directory.
            foreach (var p in Process.GetProcessesByName("DedicatedServer"))
                using (p)
                    if (!p.HasExited && p.MainModule?.FileName == Path.Combine(dir, local.BinaryName))
                    {
                        p.Kill(true);
                        await p.WaitForExitAsync();
                    }
        }
    }

    private static async Task Round(HostClient rpc, HttpClient http, int port, string dir, string game)
    {
        var server = new { target = "server" };
        async Task WaitForRound(bool running)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed.TotalSeconds < 45)
            {
                var status = await rpc.Value("game_status", server);
                if (status.TryGetProperty("health", out var h) && h.GetProperty(running ? "inRound" : "mainMenu").GetBoolean()) return;
                await Task.Delay(150);
            }
            throw new TimeoutException("Dedicated server failed to reach the requested round state.");
        }
        async Task<string> Probe(string command, string prefix)
        {
            var reply = await rpc.Value("run_console_command", new { target = "server", command });
            string line = reply.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("text").GetString()!)
                .Single(s => s.Contains(prefix, StringComparison.Ordinal));
            return line[line.IndexOf(prefix, StringComparison.Ordinal)..];
        }
        async Task<JsonElement> Full(int id) => (await rpc.Value("inspect_entity", new { target = "server", id, detail = "full" }))[0].GetProperty("details");
        await rpc.Fails("set_hull_state", new { target = "server", fire = "ignite" }, "409");
        await rpc.Fails("start_sub_test", new { target = "server", mode = "test" }, "single-player");
        await rpc.Value("start_sub_test", new { target = "server", level_seed = "MCP-phase4" });
        await WaitForRound(true);
        string scene = await Probe("smokescene", "scene ");
        Program.Check(scene.StartsWith("scene GameMode MCP-phase4 "), "default server sandbox loaded the requested level seed");
        int hullId = int.Parse(scene.Split(' ')[3]);
        var healthNow = (await rpc.Value("game_status", server)).GetProperty("health");
        var clients = await rpc.Value("multiplayer", new { target = "server", action = "clients" });
        Program.Check(healthNow.GetProperty("isMultiplayer").GetBoolean() && healthNow.GetProperty("connected").GetBoolean() &&
            healthNow.GetProperty("localCharacterId").ValueKind == JsonValueKind.Null && healthNow.GetProperty("clientCount").GetInt32() == 0 &&
            clients.GetProperty("count").GetInt32() == 0 && clients.GetProperty("clients").GetArrayLength() == 0,
            "live dedicated round reports multiplayer health and actual empty roster");
        Program.Check(await Probe("smokeroundtimer", "round timer=") == "round timer=0",
            "empty dedicated server does not start the crew-down countdown");
        Task<JsonElement> Metrics(string action, bool reset = false, int limit = 20) =>
            rpc.Value("network_metrics", new { target = "server", action, reset, limit });
        async Task<string[]> NetworkHooks()
        {
            var methods = await rpc.Value("list_harmony_patches", new { target = "server", limit = 200 });
            return methods.EnumerateArray().Where(m => m.GetProperty("patches").GetArrayLength() != 0)
                .Select(m => m.GetProperty("method").GetString()!).Where(m => m.Contains("EntityEventManager") ||
                    m.Contains("NetPeer.") || m.Contains("NetReliableSenderChannel.")).Order().ToArray();
        }
        var initialHooks = await NetworkHooks();
        async Task<JsonElement> Snapshots(object query)
        {
            using var reply = await http.PostAsJsonAsync($"http://127.0.0.1:{port}/tools/diff_entity", query);
            reply.EnsureSuccessStatusCode();
            return await reply.Content.ReadFromJsonAsync<JsonElement>();
        }
        Task<JsonElement> Snapshot(params int[] ids) => Snapshots(new { ids });
        var paused = await rpc.Value("pause_game", new { target = "server", paused = true });
        Task<JsonElement> Profile(string action) => rpc.Value("profile_runtime", new { target = "server", action });
        async Task<string[]> Patches()
        {
            var list = await rpc.Value("list_harmony_patches", new { target = "server", limit = 200 });
            return list.EnumerateArray().Where(m => m.GetProperty("patches").GetArrayLength() > 0)
                .Select(m => m.GetRawText()).Order(StringComparer.Ordinal).ToArray();
        }
        var beforeProfile = await Patches();
        await Profile("start");
        await rpc.Value("step_frames", new { target = "server", frames = 5 });
        var runtime = await Profile("read");
        var phases = runtime.GetProperty("phases").EnumerateArray().ToArray();
        double updateMs = runtime.GetProperty("totalUpdateMs").GetDouble();
        Program.Check(runtime.GetProperty("active").GetBoolean() && runtime.GetProperty("updates").GetInt64() >= 5 &&
            runtime.GetProperty("allocatedBytesDelta").GetInt64() > 0 && updateMs >= runtime.GetProperty("maxUpdateMs").GetDouble() &&
            runtime.GetProperty("maxUpdateMs").GetDouble() > 0 && !runtime.TryGetProperty("averageFps", out _) &&
            new[] { "Character.UpdateAll", "MapEntity.UpdateAll", "World.Step", "GameServer.Update" }.All(name => phases.Any(p =>
                p.GetProperty("name").ValueEquals(name) && p.GetProperty("calls").GetInt64() >= 5 && p.GetProperty("p95Ms").GetDouble() > 0 &&
                Math.Abs(p.GetProperty("sharePercent").GetDouble() - 100 * p.GetProperty("totalMs").GetDouble() / updateMs) < 0.0001)),
            "dedicated profiler measures five world steps, network, real update shares and allocation delta");
        Program.Check(!(await Profile("stop")).GetProperty("active").GetBoolean() && (await Patches()).SequenceEqual(beforeProfile),
            "dedicated stop restores the complete original patch set");
        var window = await Metrics("start");
        Program.Check(window.GetProperty("active").GetBoolean() && window.GetProperty("role").ValueEquals("server") &&
            window.GetProperty("clientCount").GetInt32() == 0 && window.GetProperty("transport").ValueKind == JsonValueKind.Null &&
            (await NetworkHooks()).Any(m => m.Contains("ServerEntityEventManager.Void CreateEvent")), "dedicated starts network sampling with native hooks and no connected transport");
        var hulls = await rpc.Value("inspect_entity", new { target = "server", query = "hull", limit = 20 });
        var rooms = hulls.EnumerateArray().Where(e => e.GetProperty("type").ValueEquals("Hull")).ToArray();
        var pos = rooms[0].GetProperty("position");
        float x = pos.GetProperty("x").GetSingle(), y = pos.GetProperty("y").GetSingle();
        var box = await rpc.Value("spawn_item", new { target = "server", identifier = "toolbox", x, y });
        int boxId = box.GetProperty("id").GetInt32();
        var prefab = await rpc.Value("inspect_prefab", new { target = "server", category = "item", identifier = "toolbox" });
        var property = await rpc.Value("set_component_field", new { target = "server", entityId = boxId, component = "ItemContainer", field = "AutoFill", value = false });
        Program.Check(prefab[0].GetProperty("identifier").ValueEquals("toolbox") && !property.GetProperty("newValue").GetBoolean(), "dedicated prefab inspection and writable component property");
        foreach (var (category, identifier) in new[] { ("job", "captain"), ("structure", "shella0deg"), ("event", "shockjock"),
            ("character", "human"), ("affliction", "burn"), ("item", "toolbox"), ("submarine", "Dugong"), ("talent", "bountyhunter") })
        {
            var row = (await rpc.Value("inspect_prefab", new { target = "server", category, identifier, include_xml = true, limit = 1 }))[0];
            string? xml = row.GetProperty("xml").GetString();
            var chain = row.GetProperty("overrides");
            Program.Check(string.Equals(row.GetProperty("identifier").GetString(), identifier, StringComparison.OrdinalIgnoreCase) &&
                (category == "submarine" ? xml == null :
                xml is { Length: > 0 and <= 4000 } && xml[0] == '<') && (category != "character" ||
                row.GetProperty("xmlTruncated").GetBoolean() && xml!.Length == 4000), "live prefab source XML for " + category);
            if (category == "talent")
                Program.Check(chain.GetArrayLength() == 2 && chain[0].GetProperty("package").ValueEquals("Dummy") &&
                    chain[0].GetProperty("path").GetString()!.EndsWith("Talent.xml") && chain[1].GetProperty("package").ValueEquals("Vanilla") &&
                    xml!.Contains("smoke=\"active\""), "live override chain identifies effective and original declarations");
            else Program.Check(chain.GetArrayLength() == 0, "no override chain for " + identifier);
        }
        var variant = (await rpc.Value("inspect_prefab", new { target = "server", category = "item", identifier = "weapondroptier1_2", include_xml = true }))[0];
        var raw = XElement.Parse(variant.GetProperty("xml").GetString()!);
        Program.Check(raw.Attribute("variantof")?.Value == "weapondroptier1_1" && raw.Element("Body") == null,
            "variant XML retains its own declaration before inheritance");
        Program.Check(!prefab[0].TryGetProperty("xml", out _) && !prefab[0].TryGetProperty("xmlTruncated", out _), "prefab XML is opt-in");
        var panels = await rpc.Value("inspect_entity", new { target = "server", query = "junctionbox", detail = "full", limit = 5 });
        Program.Check(panels.EnumerateArray().SelectMany(p => p.GetProperty("details").GetProperty("connections").EnumerateArray())
            .Any(c => c.GetProperty("name").GetString()!.Length > 0 && c.TryGetProperty("isOutput", out _) && c.TryGetProperty("lastSignal", out _) &&
                c.GetProperty("recipients").EnumerateArray().Any(r => r.GetProperty("itemId").GetInt32() > 0 &&
                    r.GetProperty("connection").GetString()!.Length > 0 && r.GetProperty("itemName").GetString()!.Length > 0)),
            "live junction box reports wired recipient item and port");
        var cell = await rpc.Value("spawn_item", new { target = "server", identifier = "batterycell", containerEntityId = boxId });
        int cellId = cell.GetProperty("id").GetInt32();
        Program.Check(cell.GetProperty("container").GetInt32() == boxId, "server spawned battery inside real toolbox inventory");
        var perf = await rpc.Value("get_perf_stats", server);
        await rpc.Fails("spawn_item", new { target = "server", identifier = "batterycell", containerEntityId = cellId }, "409");
        Program.Check((await rpc.Value("get_perf_stats", server)).GetProperty("items").GetInt32() == perf.GetProperty("items").GetInt32(), "rejected container insertion removed temporary item");
        var actor = await rpc.Value("spawn_character", new { target = "server", species = "human", x, y });
        int characterId = actor.GetProperty("id").GetInt32();
        var actorPos = actor.GetProperty("position");
        var handItem = await rpc.Value("spawn_item", new { target = "server", identifier = "wrench", characterId, placement = "player_hand" });
        int handItemId = handItem.GetProperty("id").GetInt32();
        var hand = (await Full(characterId)).GetProperty("heldItems")[0];
        Program.Check(hand.GetProperty("id").GetInt32() == handItemId && hand.GetProperty("identifier").ValueEquals("wrench") &&
            hand.GetProperty("name").GetString()!.Length > 0, "full character inspection identifies held wrench");
        var snapshots = await Snapshot(boxId, cellId, characterId, rooms[0].GetProperty("id").GetInt32());
        var net = perf.GetProperty("network");
        Program.Check(net.GetProperty("bufferedEntityEvents").GetInt32() >= 0 && net.GetProperty("clientCount").GetInt32() == 0 &&
            snapshots[0].GetProperty("contained")[0].GetInt32() == cellId && snapshots[0].GetProperty("components").EnumerateArray()
                .Any(c => c.GetProperty("type").ValueEquals("ItemContainer") && !c.GetProperty("autoFill").GetBoolean()) &&
            snapshots[1].GetProperty("container").GetInt32() == boxId && snapshots[2].GetProperty("heldItems")[0].GetInt32() == handItemId &&
            !snapshots[2].GetProperty("unconscious").GetBoolean() && snapshots[3].GetProperty("oxygen").GetDouble() >= 0 &&
            snapshots[3].GetProperty("water").GetDouble() >= 0, "live dedicated network stats and item, character and hull sync snapshots");
        foreach (var (scope, type, id) in new[] { ("items", "Item", boxId), ("characters", snapshots[2].GetProperty("type").GetString()!, characterId),
            ("hulls", "Hull", hullId) })
        {
            var scanned = (await Snapshots(new { scope, limit = 1 })).EnumerateArray().ToArray();
            Program.Check(scanned.Any(r => r.GetProperty("id").GetInt32() == id) &&
                scanned.All(r => scope == "characters" ? r.TryGetProperty("afflictions", out _) : r.GetProperty("type").ValueEquals(type)),
                "dedicated scans native " + scope + " before the Host result limit");
        }
        var all = (await Snapshots(new { })).EnumerateArray().ToArray();
        Program.Check(snapshots.EnumerateArray().All(row => all.Any(e => e.GetRawText() == row.GetRawText())), "all-scope and id snapshots use the same native fields");
        window = await Metrics("read");
        var top = window.GetProperty("topEvents").EnumerateArray().ToArray();
        Program.Check(window.GetProperty("createdEvents").GetInt64() > 0 && window.GetProperty("elapsedMs").GetInt64() > 0 &&
            window.GetProperty("sentEvents").GetInt64() == 0 && window.GetProperty("receivedEvents").GetInt64() == 0 &&
            window.GetProperty("peakBufferedEvents").GetInt32() >= window.GetProperty("bufferedEvents").GetInt32() &&
            top.Any(e => e.GetProperty("entityType").GetString()!.Length > 0 && e.GetProperty("identifier").GetString()!.Length > 0 &&
                e.GetProperty("eventType").GetString()!.Length > 0 && e.GetProperty("count").GetInt64() > 0), "dedicated counts real queued entity events during spawning and inventory changes");
        var limited = await Metrics("read", limit: 1);
        Program.Check(limited.GetProperty("topEvents").GetArrayLength() == 1 &&
            limited.GetProperty("truncated").GetBoolean() == (top.Length > 1), "dedicated limits event ranking");
        window = await Metrics("read", reset: true);
        Program.Check(window.GetProperty("active").GetBoolean() && window.GetProperty("createdEvents").GetInt64() == 0 &&
            window.GetProperty("topEvents").GetArrayLength() == 0 && !window.GetProperty("truncated").GetBoolean(), "dedicated reset atomically clears event counts and ranking");
        window = await Metrics("stop");
        var frozen = await Metrics("read");
        Program.Check(!window.GetProperty("active").GetBoolean() && window.GetProperty("elapsedMs").GetInt64() == frozen.GetProperty("elapsedMs").GetInt64() &&
            (await NetworkHooks()).SequenceEqual(initialHooks), "dedicated stop freezes window and restores original Harmony hooks");
        var invItem = await rpc.Value("spawn_item", new { target = "server", identifier = "batterycell", characterId });
        int invItemId = invItem.GetProperty("id").GetInt32();
        var floorItem = await rpc.Value("spawn_item", new { target = "server", identifier = "batterycell", characterId, placement = "world" });
        int floorItemId = floorItem.GetProperty("id").GetInt32();
        Program.Check(handItem.GetProperty("container").GetInt32() == characterId &&
            invItem.GetProperty("container").GetInt32() == characterId &&
            floorItem.GetProperty("container").ValueKind == JsonValueKind.Null &&
            Math.Abs(floorItem.GetProperty("position").GetProperty("x").GetSingle() - actorPos.GetProperty("x").GetSingle()) < 2,
            "server spawn_item supports characterId for hand, inventory and world placement");
        await rpc.Fails("spawn_item", new { target = "server", characterId, identifier = "batterycell", placement = "head" }, "409");
        foreach (var (placement, identifier) in new[] { ("head", "baseballcap"), ("inner_clothes", "bluejumpsuit1"),
            ("outer_clothes", "bodyarmor"), ("card", "idcard"), ("bag", "toolbelt") })
        {
            var worn = await rpc.Value("spawn_item", new { target = "server", characterId, identifier, placement });
            int count = (await rpc.Value("get_perf_stats", server)).GetProperty("items").GetInt32();
            await rpc.Fails("spawn_item", new { target = "server", characterId, identifier, placement }, "409");
            Program.Check(worn.GetProperty("container").GetInt32() == characterId &&
                (await rpc.Value("get_perf_stats", server)).GetProperty("items").GetInt32() == count, "dedicated equips and preserves occupied " + placement);
        }
        await rpc.Fails("control_character", new { target = "server", characterId, action = "drop", itemId = floorItemId }, "409");
        var dropped = await rpc.Value("control_character", new { target = "server", characterId, action = "drop" });
        Program.Check(dropped.GetProperty("itemId").GetInt32() == handItemId, "dedicated drops first held item");
        await rpc.Fails("control_character", new { target = "server", characterId, action = "drop", slot = 10 }, "409");
        await rpc.Value("control_character", new { target = "server", characterId, action = "drop", itemId = invItemId });
        var buddy = await rpc.Value("spawn_character", new { target = "server", species = "human", characterId, offset_x = 40, offset_y = -10 });
        int buddyId = buddy.GetProperty("id").GetInt32();
        Program.Check(Math.Abs(buddy.GetProperty("position").GetProperty("x").GetSingle() - (actorPos.GetProperty("x").GetSingle() + 40)) < 2 &&
            Math.Abs(buddy.GetProperty("position").GetProperty("y").GetSingle() - (actorPos.GetProperty("y").GetSingle() - 10)) < 2,
            "server spawn_character supports offset from characterId");
        // Pick up a nearby world item through native DoInteractionUpdate -> TryInteract.
        var near = await rpc.Value("spawn_item", new { target = "server", characterId, identifier = "batterycell", placement = "world" });
        int nearId = near.GetProperty("id").GetInt32();
        await rpc.Value("control_character", new { target = "server", characterId, action = "use", mode = "select", targetEntityId = nearId, duration_ms = 2000 });
        await rpc.Value("step_frames", new { target = "server", frames = 3 });
        var inspected = (await rpc.Value("inspect_entity", new { target = "server", id = nearId }))[0];
        Program.Check(inspected.GetProperty("details").GetProperty("container").GetInt32() == characterId, "dedicated native select hit picks up targeted item");
        var startPos = (await rpc.Value("inspect_entity", new { target = "server", id = characterId }))[0].GetProperty("position");
        await rpc.Value("control_character", new { target = "server", characterId, action = "move", direction = "right", run = true, duration_ms = 3000 });
        async Task<bool> AiEnabled() => (await rpc.Value("run_console_command", new { target = "server", command = "smokeai " + characterId }))
            .GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("text").GetString()!.Contains("AI enabled="))
            .GetProperty("text").GetString()!.EndsWith("True", StringComparison.Ordinal);
        Program.Check(!await AiEnabled(), "dedicated move suspends native NPC AI");
        await rpc.Value("step_frames", new { target = "server", frames = 35 });
        var endPos = (await rpc.Value("inspect_entity", new { target = "server", id = characterId }))[0].GetProperty("position");
        Program.Check(endPos.GetProperty("x").GetSingle() > startPos.GetProperty("x").GetSingle() + 1, "dedicated NPC advances right under move input");
        await rpc.Value("control_character", new { target = "server", action = "clear" });
        Program.Check(await AiEnabled(), "clear restores suspended NPC AI");
        await rpc.Value("control_character", new { target = "server", characterId, action = "move", direction = "down", duration_ms = 16 });
        await Task.Delay(60);
        Program.Check(await AiEnabled(), "move expiry while paused restores NPC AI");
        paused = await rpc.Value("pause_game", new { target = "server", paused = true });
        var destination = rooms[1].GetProperty("position");
        var state = await rpc.Value("set_character_state", new { target = "server", characterId, teleport = destination, afflictions = new[] { new { identifier = "burn", strength = 12 } } });
        Program.Check(state.GetProperty("afflictions").ToString().Contains("burn") && state.GetProperty("hull").GetInt32() == rooms[1].GetProperty("id").GetInt32() &&
            Math.Abs(state.GetProperty("position").GetProperty("x").GetSingle() - destination.GetProperty("x").GetSingle()) < 2, "dedicated native affliction and teleport between hulls");
        var injury = (await Snapshot(characterId))[0].GetProperty("afflictions").GetProperty("burn").GetSingle();
        Program.Check(Math.Abs(injury - state.GetProperty("afflictions").EnumerateArray().Where(f => f.GetProperty("identifier").ValueEquals("burn"))
            .Sum(f => f.GetProperty("strength").GetSingle())) < 0.001, "live character snapshot aggregates native burn strength");
        var fullActor = await Full(characterId);
        var wounds = fullActor.GetProperty("afflictions").EnumerateArray().ToArray();
        Program.Check(wounds.Any(f => f.GetProperty("identifier").ValueEquals("burn") && f.GetProperty("maxStrength").GetSingle() >= f.GetProperty("strength").GetSingle()) &&
            wounds.Select(f => f.GetProperty("strength").GetSingle()).SequenceEqual(wounds.Select(f => f.GetProperty("strength").GetSingle()).OrderDescending()) &&
            fullActor.GetProperty("vitality").GetSingle() <= fullActor.GetProperty("maxVitality").GetSingle() &&
            fullActor.TryGetProperty("oxygen", out _) && fullActor.TryGetProperty("bloodloss", out _) && fullActor.TryGetProperty("stun", out _) &&
            !fullActor.GetProperty("unconscious").GetBoolean() && fullActor.GetProperty("inventory").EnumerateArray().Any(i =>
                i.GetProperty("slotType").ValueEquals("Head") && i.GetProperty("identifier").ValueEquals("baseballcap") && i.GetProperty("condition").GetSingle() > 0) &&
            fullActor.GetProperty("ai").GetProperty("type").ValueEquals("HumanAIController") && fullActor.GetProperty("ai").TryGetProperty("objective", out _) &&
            fullActor.GetProperty("ai").GetProperty("enabled").GetBoolean(), "live full NPC inspection reads injury, vitals, worn inventory and native AI");
        state = await rpc.Value("set_character_state", new { target = "server", characterId, heal_all = true });
        Program.Check(!state.GetProperty("afflictions").ToString().Contains("burn"), "dedicated heal cleared burn");
        var gun = await rpc.Value("spawn_item", new { target = "server", identifier = "revolver", characterId, placement = "player_hand" });
        int gunId = gun.GetProperty("id").GetInt32();
        var ammo = await rpc.Value("spawn_item", new { target = "server", identifier = "revolverround", characterId });
        int ammoId = ammo.GetProperty("id").GetInt32();
        var reloaded = await rpc.Value("control_character", new { target = "server", characterId, action = "reload" });
        Program.Check(reloaded.GetProperty("weapon").GetInt32() == gunId && reloaded.GetProperty("loaded").GetInt32() == ammoId,
            "server control_character reloads held weapon for characterId");
        await rpc.Value("combat_metrics", new { target = "server", action = "start", reset = true });
        await rpc.Value("control_character", new { target = "server", characterId, action = "shoot", targetEntityId = buddyId, shots = 1 });
        var step = await rpc.Value("step_frames", new { target = "server", frames = 3 });
        Program.Check(step.GetProperty("frames").GetInt32() == 3 && Math.Abs(step.GetProperty("roundTime").GetDouble() - paused.GetProperty("roundTime").GetDouble() - 3 / 60.0) < 0.002, "dedicated pause and three fixed world updates");
        var burst = await rpc.Value("step_frames", new { target = "server", frames = 40, accelerated = true });
        Program.Check(burst.GetProperty("paused").GetBoolean() &&
            Math.Abs(burst.GetProperty("roundTime").GetDouble() - step.GetProperty("roundTime").GetDouble() - 40 / 60.0) < 0.002,
            "accelerated dedicated step preserves fixed round time");
        var metrics = await rpc.Value("combat_metrics", new { target = "server", action = "stop" });
        Program.Check(metrics.GetProperty("shotsFired").GetInt32() >= 1, "server control_character aimed and fired a projectile");
        await rpc.Value("control_character", new { target = "server", action = "clear" });
        var room = (await rpc.Value("inspect_entity", new { target = "server", id = hullId }))[0];
        var summary = (await rpc.Value("inspect_entity", new { target = "server", id = hullId, detail = "summary" }))[0];
        Program.Check(room.GetRawText() == summary.GetRawText() && room.GetProperty("details").EnumerateObject().Count() == 2,
            "default and explicit summary preserve the original hull fields");
        await rpc.Value("set_character_state", new { target = "server", characterId = buddyId, teleport = room.GetProperty("position") });
        await rpc.Fails("set_hull_state", new { target = "server", fire = "extinguish" }, "hullId");
        var before = await Full(hullId);
        var changed = await rpc.Value("set_hull_state", new { target = "server", characterId = buddyId, water_percent = 23.5,
            oxygen_percent = 35, fire = "ignite", fire_size = 60, breach = true });
        var after = await Full(hullId);
        int wallId = changed.GetProperty("breachedWallId").GetInt32();
        Program.Check(changed.GetProperty("hullId").GetInt32() == hullId && after.GetProperty("fireCount").GetInt32() == before.GetProperty("fireCount").GetInt32() + 1 &&
            after.GetProperty("fires")[0].GetProperty("size").GetProperty("x").GetSingle() == 60 && after.GetProperty("fires")[0].TryGetProperty("position", out _) &&
            after.GetProperty("gapCount").GetInt32() > before.GetProperty("gapCount").GetInt32() &&
            after.GetProperty("openGaps").GetInt32() > before.GetProperty("openGaps").GetInt32() && after.TryGetProperty("lethalPressure", out _) &&
            Math.Abs(after.GetProperty("water").GetSingle() - 23.5) < 0.01 && Math.Abs(after.GetProperty("oxygen").GetSingle() - 35) < 0.01 &&
            await Probe($"smokebreach {wallId} {hullId}", "breached=") == "breached=True", "live water, oxygen, native fire and fully damaged wall with a linked open gap");
        var outFire = await rpc.Value("set_hull_state", new { target = "server", hullId, fire = "extinguish" });
        Program.Check(outFire.GetProperty("fireCount").GetInt32() == 0 && outFire.GetProperty("breachedWallId").ValueKind == JsonValueKind.Null,
            "extinguish removes all native hull fires");
        await rpc.Value("set_hull_state", new { target = "server", hullId, fire = "ignite" });
        await rpc.Value("run_console_command", new { target = "server", command = "smokedamage " + characterId });
        var cleanup = await rpc.Value("cleanup_entities", new { target = "server", ids = new[] { boxId, handItemId, invItemId, floorItemId, buddyId, gunId, ammoId }, remove_dead = true, repair_submarine = true });
        Program.Check(cleanup.GetProperty("queuedIds").EnumerateArray().Any(id => id.GetInt32() == characterId) &&
            cleanup.GetProperty("repairedSections").GetInt32() > 0 && cleanup.GetProperty("repairedDevices").GetInt32() > 0 &&
            cleanup.GetProperty("drainedHulls").GetInt32() > 0, "dedicated cleanup found corpse, repaired broken wall and equipment, drained water");
        var repaired = await Full(hullId);
        Program.Check(repaired.GetProperty("fireCount").GetInt32() == 0 && repaired.GetProperty("water").GetSingle() == 0 &&
            repaired.GetProperty("oxygen").GetSingle() == 100 && repaired.GetProperty("openGaps").GetInt32() <= before.GetProperty("openGaps").GetInt32() &&
            await Probe($"smokebreach {wallId} {hullId}", "breached=") == "breached=False", "repair extinguishes, drains, replenishes oxygen and closes the native breach");
        await rpc.Value("pause_game", new { target = "server", paused = false });
        await Task.Delay(150);
        await rpc.Fails("inspect_entity", new { target = "server", id = cellId }, "404");
        await rpc.Fails("inspect_entity", new { target = "server", id = characterId }, "404");
        await Metrics("start");
        await Profile("start");
        await rpc.Value("end_round", server);
        await WaitForRound(false);
        Program.Check(!(await Metrics("read")).GetProperty("active").GetBoolean() && (await NetworkHooks()).SequenceEqual(initialHooks),
            "dedicated round end releases active network hooks");
        Program.Check(!(await Profile("read")).GetProperty("active").GetBoolean() && (await Patches()).SequenceEqual(beforeProfile),
            "dedicated round end releases active profiler and preserves original patches");
        await rpc.Value("start_sub_test", new { target = "server", mode = "mission", level_seed = "MCP-mission" });
        await WaitForRound(true);
        Program.Check((await Probe("smokescene", "scene ")).StartsWith("scene CoOpMode MCP-mission "), "dedicated mission mode loads its own requested seed");
        await rpc.Fails("start_sub_test", new { target = "server", submarine = "Dugong" }, "end_round_first");

        // Option A: load a .sub directly from disk, verify error guards keep the active round alive, then hot-reload v1 -> v2 in one call.
        string subDir = Directory.CreateDirectory(Path.Combine(dir, "Submarines")).FullName;
        string testSub = Path.Combine(subDir, "McpCircuitTest.sub");
        string corruptSub = Path.Combine(subDir, "Corrupt.sub");
        File.WriteAllText(corruptSub, "not a gzip submarine");
        void WriteVariant(string probeValue)
        {
            XDocument doc;
            using (var src = File.OpenRead(Path.Combine(game, "Content/Submarines/Dugong.sub")))
            using (var gz = new GZipStream(src, CompressionMode.Decompress))
                doc = XDocument.Load(gz);
            doc.Root!.SetAttributeValue("name", "McpCircuitTest");
            var memory = doc.Root.Elements("Item").First(e => (string?)e.Attribute("identifier") == "memorycomponent");
            memory.Element("MemoryComponent")!.SetAttributeValue("Value", probeValue);
            using var dst = File.Create(testSub);
            using var gzOut = new GZipStream(dst, CompressionMode.Compress);
            doc.Save(gzOut);
        }
        static string[] MemoryValues(JsonElement items) => items.EnumerateArray()
            .SelectMany(e => e.GetProperty("details").GetProperty("components").EnumerateArray())
            .Where(c => c.GetProperty("type").ValueEquals("MemoryComponent"))
            .Select(c => c.GetProperty("fields").GetProperty("Value").GetString() ?? "").ToArray();
        WriteVariant("CircuitProbeV1");
        await rpc.Fails("start_sub_test", new { target = "server", sub_path = Path.Combine(Path.GetPathRoot(dir)!, "outside.sub"), end_round_first = true }, "inside");
        await rpc.Fails("start_sub_test", new { target = "server", sub_path = Path.Combine(subDir, "Missing.sub"), end_round_first = true }, "404");
        await rpc.Fails("start_sub_test", new { target = "server", sub_path = corruptSub, end_round_first = true }, "corrupted");
        Program.Check((await rpc.Value("game_status", server)).GetProperty("health").GetProperty("inRound").GetBoolean(),
            "rejected sub_path does not end the running round");
        var v1Start = await rpc.Value("start_sub_test", new { target = "server", sub_path = "Submarines/McpCircuitTest.sub", end_round_first = true, level_seed = "MCP-sub-v1" });
        Program.Check(v1Start.GetProperty("submarine").ValueEquals("McpCircuitTest") &&
            v1Start.GetProperty("file_path").GetString()!.EndsWith("McpCircuitTest.sub", StringComparison.OrdinalIgnoreCase),
            "start_sub_test loaded relative sub_path from disk while ending previous round");
        await WaitForRound(true);
        var v1Probe = await rpc.Value("inspect_entity", new { target = "server", query = "memorycomponent", detail = "full", limit = 20 });
        Program.Check(MemoryValues(v1Probe).Contains("CircuitProbeV1") &&
            v1Probe[0].GetProperty("details").TryGetProperty("connections", out _),
            "v1 .sub circuit component is loaded and inspectable");

        WriteVariant("CircuitProbeV2");
        await rpc.Value("start_sub_test", new { target = "server", sub_path = testSub, end_round_first = true, level_seed = "MCP-sub-v2" });
        await WaitForRound(true);
        var v2Probe = await rpc.Value("inspect_entity", new { target = "server", query = "memorycomponent", limit = 20 });
        var v2Values = MemoryValues(v2Probe);
        Program.Check(v2Values.Contains("CircuitProbeV2") && !v2Values.Contains("CircuitProbeV1"),
            "modified .sub reloaded from disk without restarting server");

        var refreshed = await rpc.Value("start_sub_test", new { target = "server", submarine = "Dugong", refresh = true, end_round_first = true, level_seed = "MCP-refresh" });
        Program.Check(refreshed.GetProperty("submarine").ValueEquals("Dugong"), "named submarine start with refresh: true and end_round_first: true succeeds");
        await WaitForRound(true);
        await rpc.Value("end_round", server);
    }
}
