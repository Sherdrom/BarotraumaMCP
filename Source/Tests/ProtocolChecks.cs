using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Buffers.Binary;
using System.IO.Compression;

namespace Smoke;

internal sealed class HostClient : IDisposable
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
        if (line == null) throw new Exception("Host exited: " + await errors);
        var result = JsonSerializer.Deserialize<JsonElement>(line);
        if (result.GetProperty("id").GetInt32() != id || result.GetProperty("jsonrpc").GetString() != "2.0" || !result.TryGetProperty("result", out var value))
            throw new Exception(line);
        return value;
    }

    internal async Task Handshake(string version)
    {
        var init = await Rpc("initialize", new { protocolVersion = version, capabilities = new { }, clientInfo = new { name = "smoke", version = "1" } });
        Program.Check(init.GetProperty("protocolVersion").GetString() == version, "stdio handshake " + version);
        await Send(new { jsonrpc = "2.0", method = "notifications/initialized" });
        await Rpc("ping", new { });
    }

    internal async Task CheckCatalog()
    {
        var list = await Rpc("tools/list", new { });
        var names = list.GetProperty("tools").EnumerateArray().Select(x => x.GetProperty("name").GetString()).Order().ToArray();
        const string expected = "game_status launch_game stop_game read_crash_logs build_mod reload_mod get_console_logs list_mods list_harmony_patches inspect_prefab inspect_entity set_component_field capture_screenshot inspect_ui start_sub_test end_round run_console_command spawn_item spawn_character set_character_state cleanup_entities plugin_unload plugin_load";
        const string phaseTwo = "pause_game step_frames control_character get_perf_stats combat_metrics interact_ui";
        Program.Check(names.SequenceEqual((expected + " " + phaseTwo).Split(' ').Order()), "all 29 dev tool schemas advertised");
        Program.Check(list.GetProperty("tools").EnumerateArray().All(t =>
        {
            var schema = t.GetProperty("inputSchema");
            return !schema.TryGetProperty("oneOf", out _) && !schema.TryGetProperty("allOf", out _);
        }), "advertised tool schemas stay flat without top-level oneOf/allOf");
        foreach (var tool in list.GetProperty("tools").EnumerateArray().Where(t => !t.GetProperty("name").ValueEquals("build_mod")))
        {
            var targets = tool.GetProperty("inputSchema").GetProperty("properties").GetProperty("target").GetProperty("enum");
            string[] expectedTargets = tool.GetProperty("name").ValueEquals("spawn_item")
                ? ["client", "server", "world", "player_hand", "player_inventory"] : ["client", "server"];
            Program.Check(targets.EnumerateArray().Select(v => v.GetString()).SequenceEqual(expectedTargets), tool.GetProperty("name") + " target schema");
        }
        await Fails("game_status", new { target = "invalid" }, "target");
        await Fails("spawn_item", new { identifier = "batterycell", target = "server", containerEntityId = 1, placement = "world" }, "destination");
        await Fails("spawn_item", new { identifier = "batterycell", target = "server", containerEntityId = 1, characterId = 2 }, "destination");
        await Fails("spawn_item", new { identifier = "batterycell", target = "server", characterId = 2, x = 0, y = 0 }, "destination");
        await Fails("spawn_character", new { species = "human", target = "server", characterId = 2, x = 0, y = 0 }, "characterId");
        await Fails("set_character_state", new { characterId = 1, heal_all = false }, "Supply");
        await Fails("set_character_state", new { afflictions = new[] { new { identifier = "burn", strength = -1 } } }, "strength");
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
