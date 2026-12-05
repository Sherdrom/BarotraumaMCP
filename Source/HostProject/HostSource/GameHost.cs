using System.Net;
using System.Text;
using System.Text.Json;

namespace BarotraumaMCP;

internal sealed class GameHost(bool server) : IDisposable
{
    private readonly LocalGame game = new(server);
    private readonly HttpClient http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(120) };

    internal static object Text(string text, bool isError = false) => new { content = new[] { new { type = "text", text } }, isError };
    private static object Json(object value, bool error = false) => Text(JsonSerializer.Serialize(value), error);

    private async Task<JsonElement> Request(string name, object? args = null, CancellationToken token = default)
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
                throw new HttpRequestException($"Game {(int)response.StatusCode}: {body}", null, response.StatusCode);
            return JsonSerializer.Deserialize<JsonElement>(body);
        }
    }

    internal async Task<object> Call(string name, JsonElement a)
    {
        switch (name)
        {
            case "game_status":
                var pids = game.Pids();
                try { return Json(new { running = pids.Length > 0, pids, online = true, health = await Request("health") }); }
                catch (Exception ex)
                {
                    var (approvalStatus, reason) = game.DiagnoseOffline(pids.Length > 0, ex);
                    return Json(new { running = pids.Length > 0, pids, online = false, approvalStatus, reason });
                }
            case "launch_game":
                await game.Launch();
                int wait = a.Int("wait_ready_seconds", 0, 0, 60);
                return Json(new { launchRequested = true, health = wait == 0 ? (JsonElement?)null : await WaitReady(wait) });
            case "stop_game":
                await Stop();
                return Json(new { running = false });
            case "read_crash_logs": return Json(game.Crash(a));
            case "build_mod":
                var build = await LocalGame.Build(game.Project(game.ModDir(a.Text("mod")), a), a.Text("configuration", "Debug"));
                return Json(build, build.exitCode != 0 || build.timedOut);
            case "reload_mod": return await Reload(a);
            case "click_ui": case "set_ui_text":
                var ui = await Request(name, a);
                return Json(ui, ui.TryGetProperty("error", out _));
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

    private async Task<object> Reload(JsonElement a)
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
                try { build = await LocalGame.Build(project, "Debug"); }
                catch (Exception ex) { buildError = ex.Message; }
                if (buildError != null || build is { exitCode: not 0 } or { timedOut: true })
                {
                    try { return Json(new { build, buildError, restored = await Request("plugin_load", args) }, true); }
                    catch (Exception restore) { return Json(new { build, buildError, restoreError = restore.Message }, true); }
                }
            }
            return Json(new { unloaded, build, loaded = await Request("plugin_load", args), restarted = false });
        }
        catch (Exception ex) when (allowRestart &&
            (ex is IOException or OperationCanceledException || ex is HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError }))
        {
            // Recheck the process identity before acting on a different or stale loopback service.
            var current = game.Pids();
            if (current.Any(pid => pid != originalPid)) throw new InvalidOperationException("The client process changed during reload.", ex);
            if (current.Length > 0) await Stop();
            try { if (project != null && build == null) build = await LocalGame.Build(project, "Debug"); }
            finally { await game.Launch(); }
            var ready = await WaitReady(60, mainMenu: true);
            var after = await Request("list_mods", new { });
            bool loaded = after.GetProperty("plugins").EnumerateArray().Any(p => p.GetProperty("path").GetString() == folder);
            return Json(new { restarted = true, reason = ex.Message, build, ready, loaded },
                !loaded || build is { exitCode: not 0 } or { timedOut: true });
        }
    }

    public void Dispose() => http.Dispose();
}
