using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace BarotraumaMCP;

internal sealed class GameHost : IDisposable
{
    private readonly bool server;
    private readonly LocalGame game;
    private readonly BuildTrust trust;

    internal GameHost(bool server, UserConfirmation confirmation)
    {
        this.server = server;
        game = new LocalGame(server);
        trust = new BuildTrust(game, confirmation);
    }

    private readonly HttpClient http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(120) };

    internal static object Text(string text, bool isError = false) => new { content = new[] { new { type = "text", text } }, isError };
    private static object Json(object value, bool error = false) => Text(JsonSerializer.Serialize(value), error);

    private async Task<JsonElement> Request(string name, object? args = null, CancellationToken token = default, bool privateErrors = false)
    {
        string variable = server ? "BAROTRAUMA_MCP_SERVER_URL" : "BAROTRAUMA_MCP_URL";
        string address = Environment.GetEnvironmentVariable(variable) ?? (server ? "http://127.0.0.1:27096" : "http://127.0.0.1:27095");
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != "http" ||
            url.Host is not ("127.0.0.1" or "localhost") || url.AbsolutePath != "/" || url.UserInfo != "" || url.Query != "" || url.Fragment != "")
            throw new ArgumentException(variable + " must be a local HTTP origin.");
        using var request = new HttpRequestMessage(args == null ? HttpMethod.Get : HttpMethod.Post,
            new Uri(url, args == null ? "/health" : "/tools/" + name));
        if (args != null) request.Content = new StringContent(JsonSerializer.Serialize(args), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, token); }
        catch (HttpRequestException ex) { throw new IOException($"Game plugin offline at {url.Authority}: {ex.Message}", ex); }
        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(token);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Game {(int)response.StatusCode}: " + (privateErrors ? "Multiplayer connection request failed." : body), null, response.StatusCode);
            return JsonSerializer.Deserialize<JsonElement>(body);
        }
    }

    internal static async Task<object> DiffEntities(GameHost server, GameHost client, JsonElement args)
    {
        var ids = Catalog.EntityIds(args);
        string scope = args.Text("scope", "all");
        object query = ids == null ? new { scope } : new { ids = ids.Distinct().ToArray() };
        async Task<Dictionary<ushort, JsonElement>> Snapshot(GameHost host, string side)
        {
            try
            {
                var rows = await host.Request("diff_entity", query);
                return rows.EnumerateArray().ToDictionary(row => row.GetProperty("id").GetUInt16());
            }
            catch (Exception ex) { throw new IOException(side + ": " + ex.Message, ex); }
        }

        var s = Snapshot(server, "server");
        var c = Snapshot(client, "client");
        var both = Task.WhenAll(s, c);
        try { await both; }
        catch when (both.Exception != null)
        {
            throw new IOException(string.Join(" / ", both.Exception.InnerExceptions.Select(e => e.Message)));
        }
        var tolerance = args.TryGetProperty("position_tolerance", out var t) ? t.GetDouble() : 5;
        var (serverRows, clientRows) = (s.Result, c.Result);
        var comparedIds = ids ?? serverRows.Keys.Union(clientRows.Keys).ToArray();
        var compared = comparedIds.Select(id =>
        {
            bool onServer = serverRows.TryGetValue(id, out var left), onClient = clientRows.TryGetValue(id, out var right);
            string? missingOn = onServer ? (onClient ? null : "client") : (onClient ? "server" : "both");
            double? positionDelta = null;
            var diffs = new List<object>();
            if (missingOn == null)
            {
                var a = left.GetProperty("position");
                var b = right.GetProperty("position");
                double dx = a.GetProperty("x").GetDouble() - b.GetProperty("x").GetDouble();
                double dy = a.GetProperty("y").GetDouble() - b.GetProperty("y").GetDouble();
                positionDelta = Math.Sqrt(dx * dx + dy * dy);
                if (positionDelta > tolerance) diffs.Add(new { field = "position", server = a, client = b });
                CompareFields("", left, right, diffs);
            }
            return new { id, inSync = missingOn == null && diffs.Count == 0, missingOn, positionDelta, diffs };
        });
        if (ids != null)
        {
            var results = compared.ToArray();
            return Json(new { inSync = results.All(r => r.inSync), results });
        }

        var desyncs = compared.Where(r => !r.inSync).ToArray();
        int limit = args.Int("limit", 20, 1, 100);
        var worst = desyncs.OrderByDescending(r => r.missingOn != null).ThenByDescending(r => r.diffs.Count)
            .ThenByDescending(r => r.positionDelta).ThenBy(r => r.id).Take(limit).Select(r =>
            {
                var row = serverRows.TryGetValue(r.id, out var left) ? left : clientRows[r.id];
                return new { r.id, type = row.GetProperty("type"), identifier = row.GetProperty("identifier"),
                    r.inSync, r.missingOn, r.positionDelta, r.diffs };
            });
        return Json(new { inSync = desyncs.Length == 0, scope,
            scanned = new { server = serverRows.Count, client = clientRows.Count, union = comparedIds.Length },
            desyncCount = desyncs.Length, truncated = desyncs.Length > limit, results = worst });
    }

    private static void CompareFields(string field, JsonElement a, JsonElement b, List<object> diffs)
    {
        if (a.ValueKind == b.ValueKind)
        {
            switch (a.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var key in a.EnumerateObject().Select(p => p.Name).Union(b.EnumerateObject().Select(p => p.Name)))
                    {
                        if (field == "" && key == "position") continue;
                        a.TryGetProperty(key, out var av);
                        b.TryGetProperty(key, out var bv);
                        CompareFields(field == "" ? key : field + "." + key, av, bv, diffs);
                    }
                    return;
                case JsonValueKind.Array when field == "components" && a.GetArrayLength() == b.GetArrayLength():
                    for (int i = 0; i < a.GetArrayLength(); i++) CompareFields($"components[{i}]", a[i], b[i], diffs);
                    return;
                case JsonValueKind.Number:
                    if (Math.Abs(a.GetDouble() - b.GetDouble()) <= 0.001) return;
                    break;
                case JsonValueKind.Array when field is "heldItems" or "contained":
                    if (a.EnumerateArray().Select(i => i.GetUInt16()).ToHashSet().SetEquals(b.EnumerateArray().Select(i => i.GetUInt16()))) return;
                    break;
                case JsonValueKind.String:
                    if (a.ValueEquals(b.GetString())) return;
                    break;
                case JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null: return;
            }
        }
        diffs.Add(new { field, server = a.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : a,
            client = b.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : b });
    }

    private async Task<object> Multiplayer(JsonElement a)
    {
        if (!a.GetProperty("action").ValueEquals("connect")) return Json(await Request("multiplayer", a));
        // Resolve DNS on the Host so a slow lookup cannot stall the game's main thread.
        var (host, port) = Catalog.ServerAddress(a.Text("endpoint", "127.0.0.1:27015"));
        if (!IPAddress.TryParse(host, out var address))
        {
            using var lookup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(host, lookup.Token);
                address = addresses.FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
            }
            catch (SocketException) { throw new ArgumentException("Cannot resolve endpoint host."); }
            catch (OperationCanceledException) { throw new TimeoutException("Endpoint lookup timed out."); }
            if (address == null) throw new ArgumentException("Cannot resolve endpoint host.");
        }
        var fields = a.EnumerateObject().Where(p => p.Name != "wait_connected_seconds").ToDictionary(p => p.Name, p => p.Value);
        fields["endpoint"] = JsonSerializer.SerializeToElement(new IPEndPoint(address, port).ToString());
        bool privateErrors = a.TryGetProperty("password", out _);
        var reply = await Request("multiplayer", fields, privateErrors: privateErrors);
        bool connected = reply.GetProperty("connected").GetBoolean();
        int seconds = a.Int("wait_connected_seconds", 0, 0, 30);
        if (seconds == 0 || connected) return Json(new { connected, connecting = reply.GetProperty("connecting").GetBoolean() });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try
        {
            while (true)
            {
                var health = await Request("health", token: timeout.Token, privateErrors: privateErrors);
                if (health.GetProperty("connected").GetBoolean()) return Json(new { connected = true, connecting = false });
                if (!health.GetProperty("connecting").GetBoolean()) throw new IOException("Client disconnected before completing the handshake.");
                await Task.Delay(150, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"Client did not connect within {seconds}s.");
        }
    }

    internal async Task<object> Call(string name, JsonElement a, CancellationToken token)
    {
        switch (name)
        {
            case "multiplayer": return await Multiplayer(a);
            case "game_status":
                var pids = game.Pids();
                try { return Json(new { running = pids.Length > 0, pids, online = true, buildApprovalForm = trust.SupportsPrompt, health = await Request("health") }); }
                catch (Exception ex)
                {
                    var (approvalStatus, reason) = game.DiagnoseOffline(pids.Length > 0, ex);
                    return Json(new { running = pids.Length > 0, pids, online = false, buildApprovalForm = trust.SupportsPrompt, approvalStatus, reason });
                }
            case "approve_dlls":
                return Json(await trust.ApproveDeployed(a.Text("action") == "check", token));
            case "launch_game":
                await game.Launch(() => trust.BeforeClientLaunch(token));
                int wait = a.Int("wait_ready_seconds", 0, 0, 60);
                return Json(new { launchRequested = true, health = wait == 0 ? (JsonElement?)null : await WaitReady(wait) });
            case "stop_game":
                await Stop();
                return Json(new { running = false });
            case "read_crash_logs": return Json(game.Crash(a));
            case "build_mod":
                string folder = game.ModDir(a.Text("mod"));
                var build = await trust.Build(folder, game.Project(folder, a), a.Text("configuration", "Debug"), token);
                return Json(build, build.exitCode != 0 || build.timedOut);
            case "reload_mod": return await Reload(a, token);
            case "interact_ui":
                var ui = await Request(name, a);
                return Json(ui, ui.TryGetProperty("error", out _));
            case "step_frames" when !server && a.Flag("accelerated"):
                throw new ArgumentException("Accelerated stepping requires an empty dedicated server.");
            case "pause_game": case "step_frames": case "control_character": case "get_perf_stats": case "combat_metrics":
                return Json(await Request(name, a));
            case "capture_screenshot":
                var image = await Request(name, a);
                return new { content = new object[] {
                    new { type = "image", mimeType = "image/png", data = image.GetProperty("data").GetString() },
                    new { type = "text", text = JsonSerializer.Serialize(new { width = image.GetProperty("width"),
                        height = image.GetProperty("height"), path = image.GetProperty("path") }) } }, isError = false };
            default: return Json(await Request(name, a));
        }
    }

    private async Task Stop()
    {
        var pids = game.Pids();
        if (server && pids.Length != 0)
        {
            try
            {
                var health = await Request("health");
                if (!pids.Contains(health.GetProperty("pid").GetInt32())) throw new InvalidOperationException("Server plugin PID differs from the local executable.");
                await Request("run_console_command", new { command = "quit" });
                await game.WaitForExit(pids);
                return;
            }
            catch (IOException) { /* Offline plugin: fall back to the platform's normal termination signal. */ }
        }
        await game.Stop(pids);
    }

    private async Task<JsonElement> WaitReady(int seconds, bool mainMenu = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        Exception? lastError = null;
        try
        {
            while (true)
            {
                try
                {
                    var health = await Request("health", token: timeout.Token);
                    lastError = null;
                    bool screenReady = health.TryGetProperty("screen", out var screen) && screen.ValueKind == JsonValueKind.String;
                    if (health.GetProperty("alive").GetBoolean() && screenReady && (!mainMenu || health.GetProperty("mainMenu").GetBoolean())) return health;
                }
                catch (Exception ex) when (!timeout.IsCancellationRequested) { lastError = ex; }
                await Task.Delay(250, timeout.Token);
            }
        }
        catch (OperationCanceledException)
        {
            var diagnosis = game.DiagnoseOffline(game.Pids().Length > 0, lastError);
            throw new TimeoutException($"Plugin not ready after {seconds}s: {diagnosis.Reason}");
        }
    }

    private async Task<object> Reload(JsonElement a, CancellationToken token)
    {
        string mod = a.Text("mod"), folder = game.ModDir(mod);
        if (mod.Equals("BarotraumaMCP", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Cannot reload BarotraumaMCP itself.");
        var health = await Request("health");
        var mods = await Request("list_mods", new { });
        var target = mods.GetProperty("plugins").EnumerateArray().SingleOrDefault(p => p.GetProperty("path").GetString() == folder);
        if (target.ValueKind == JsonValueKind.Undefined || !target.GetProperty("unloadable").GetBoolean())
            throw new ArgumentException("Expected a loaded, unloadable native plugin in " + folder);
        string? project = a.Flag("build", true) ? game.Project(folder, a) : null;
        if (health.GetProperty("inRound").GetBoolean())
        {
            if (!a.Flag("end_round_first")) throw new InvalidOperationException("Return to the main menu or set end_round_first.");
            await Request("end_round", new { });
            health = await Request("health");
        }
        if (!health.GetProperty("mainMenu").GetBoolean()) throw new InvalidOperationException("Return to the main menu first.");
        var args = new { mod };
        JsonElement? unloaded = null;
        LocalGame.CommandResult? build = null;
        int originalPid = health.GetProperty("pid").GetInt32();
        bool allowRestart = a.Flag("fallback_restart") && game.Pids().SequenceEqual([originalPid]);
        try
        {
            unloaded = await Request("plugin_unload", args);
            if (project != null)
            {
                string? buildError = null;
                try { build = await trust.Build(folder, project, "Debug", token); }
                catch (Exception ex) when (!token.IsCancellationRequested) { buildError = ex.Message; }
                if (buildError != null || build is { exitCode: not 0 } or { timedOut: true })
                {
                    try { return Json(new { build, buildError, restored = await Request("plugin_load", args) }, true); }
                    catch (Exception restore) { return Json(new { build, buildError, restoreError = restore.Message }, true); }
                }
            }
            return Json(new { unloaded, build, loaded = await Request("plugin_load", args), restarted = false });
        }
        catch (Exception ex) when (allowRestart && !token.IsCancellationRequested &&
            (ex is IOException or OperationCanceledException || ex is HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError } ||
             (!server && ex is HttpRequestException { StatusCode: HttpStatusCode.Conflict } &&
              ex.Message.Contains("Confirm the updated plugin", StringComparison.Ordinal) &&
              trust.HasPendingApproval(folder))))
        {
            // Recheck the process identity before acting on a different or stale loopback service.
            var current = game.Pids();
            if (current.Any(pid => pid != originalPid)) throw new InvalidOperationException("The client process changed during reload.", ex);
            if (current.Length > 0) await Stop();
            try { if (project != null && build == null) build = await trust.Build(folder, project, "Debug", token); }
            finally { await game.Launch(() => trust.BeforeClientLaunch(token)); }
            var ready = await WaitReady(60, mainMenu: true);
            var after = await Request("list_mods", new { });
            bool loaded = after.GetProperty("plugins").EnumerateArray().Any(p => p.GetProperty("path").GetString() == folder);
            return Json(new { restarted = true, reason = ex.Message, build, ready, loaded },
                !loaded || build is { exitCode: not 0 } or { timedOut: true });
        }
    }

    public void Dispose() => http.Dispose();
}
