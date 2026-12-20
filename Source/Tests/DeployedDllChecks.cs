using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace Smoke;

internal sealed partial class HostClient
{
    internal static async Task CheckDeployedDlls(string host, string scratch, int port, ProcessStartInfo fixture)
    {
        string game = Directory.CreateDirectory("deployed-game").FullName;
        string data = Directory.CreateDirectory(Path.Combine(game, "Data")).FullName;
        string native = Path.Combine(data, "approvedassemblies.xml"), state = Path.Combine(data, "barotraumamcp-build-trust.xml");
        string config = Path.Combine(game, "config_player.xml");
        string local = Directory.CreateDirectory(Path.Combine(game, "LocalMods", "Example")).FullName;
        string workshop = Directory.CreateDirectory(Path.Combine(scratch, "workshop", "content", "602960", "42")).FullName;
        string manifest = Path.Combine(local, "PluginInfo.xml");
        string other = Program.Platform == "Windows" ? "Mac" : "Windows";
        string info = $"""
            <PluginInfos>
              <MainAssemblyInfo assemblypath='%ModDir%/Client.dll' targets='Client' platforms='{Program.Platform}'/>
              <ExtraAssemblyInfo assemblypath='%ModDir%/Server.dll' targets='Server'/>
              <MainAssemblyInfo assemblypath='%ModDir%/ignored.dll' platforms='{other}'/>
            </PluginInfos>
            """;
        var files = new List<string>();
        foreach (string folder in new[] { local, workshop })
        {
            File.WriteAllText(Path.Combine(folder, "filelist.xml"), "<contentpackage><PluginInfo file='%ModDir%/PluginInfo.xml'/></contentpackage>");
            File.WriteAllText(Path.Combine(folder, "PluginInfo.xml"), info);
            foreach (string name in new[] { "Client.dll", "Server.dll" })
            {
                string path = Path.Combine(folder, name);
                files.Add(path);
                File.WriteAllText(path, "initial " + path);
            }
        }
        File.WriteAllText(Path.Combine(local, "undeclared.dll"), "not a plugin");
        var packages = new XElement("regularpackages",
            new XElement("package", new XAttribute("path", "LocalMods/Example/filelist.xml")),
            new XElement("package", new XAttribute("path", Path.Combine(workshop, "filelist.xml"))));
        new XElement("config", new XElement("contentpackages", packages)).Save(config);
        string enabled = File.ReadAllText(config);
        static string Key(string path) => path.Replace(Path.DirectorySeparatorChar, '/');
        static string Md5(string path) => Convert.ToHexString(MD5.HashData(File.ReadAllBytes(path)));
        static XElement Entry(string path, string hash) => new("ApprovedAssembly", new XAttribute("filePath", Key(path)), new XAttribute("hash", hash));
        new XElement("ApprovedAssemblies", Entry(files[0], "0000000"), Entry("old.dll", Md5(files[1])), Entry("unrelated", "1234567")).Save(native);
        string original = File.ReadAllText(native);
        bool Saved(string file) => XElement.Load(native).Elements().Any(e => (string?)e.Attribute("filePath") == Key(file) &&
            (string?)e.Attribute("hash") == Md5(file));
        var check = new { action = "check" };
        var request = new { action = "request" };
        var forms = new { elicitation = new { form = new { } } };
        using var client = new HostClient(host, game, port);
        await client.Handshake("2025-06-18", forms);
        int prompts = 0;
        string action = "accept", scope = "once";
        Action? duringPrompt = null;
        client.OnConfirmation = async packet =>
        {
            prompts++;
            var p = packet.GetProperty("params");
            var field = p.GetProperty("requestedSchema").GetProperty("properties").GetProperty("scope");
            string message = p.GetProperty("message").GetString()!;
            Program.Check(field.GetProperty("enum").EnumerateArray().Single().ValueEquals("once") &&
                !field.TryGetProperty("default", out _) && !message.Contains("undeclared.dll") && !message.Contains("ignored.dll") &&
                files.Where(f => !Saved(f)).All(f => message.Contains(f) && message.Contains(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))))),
                "one-time deployed approval shows only current platform paths and SHA-256");
            duringPrompt?.Invoke();
            await client.Send(new { jsonrpc = "2.0", id = packet.GetProperty("id"), result = new { action, content = new { scope } } });
        };

        var scan = await client.Value("approve_dlls", check);
        Program.Check(scan.GetProperty("changes").EnumerateArray().Select(d => d.GetProperty("status").GetString())
            .SequenceEqual(["Modified", "Moved", "New", "New"]) && prompts == 0 && !File.Exists(state) &&
            File.ReadAllText(native) == original, "read-only check detects local and workshop DLLs without a project or build");
        using (var unsupported = new HostClient(host, game, port))
        {
            await unsupported.Handshake("2025-11-25");
            await unsupported.Fails("approve_dlls", request, "form unavailable");
        }
        foreach ((string answer, string value) in new[] { ("decline", "once"), ("cancel", "once"), ("accept", "always") })
        {
            action = answer;
            scope = value;
            await client.Fails("approve_dlls", request, "not authorized");
        }
        scope = "once";
        duringPrompt = () => File.AppendAllText(files[0], "replaced");
        await client.Fails("approve_dlls", request, "changed");
        duringPrompt = () => File.WriteAllText(manifest, "<PluginInfos/>");
        await client.Fails("approve_dlls", request, "changed");
        File.WriteAllText(manifest, info);
        duringPrompt = () => File.WriteAllText(config, "<config><contentpackages/></config>");
        await client.Fails("approve_dlls", request, "changed");
        File.WriteAllText(config, enabled);
        duringPrompt = null;
        File.WriteAllText(manifest, info.Replace("Server.dll", "../outside.dll"));
        await client.Fails("approve_dlls", request, "relative path");
        File.WriteAllText(manifest, info.Replace("Server.dll", "missing.dll"));
        await client.Fails("approve_dlls", request, "Missing enabled DLL");
        string link = Path.Combine(local, "linked.dll");
        File.CreateSymbolicLink(link, files[2]);
        File.WriteAllText(manifest, info.Replace("Server.dll", "linked.dll"));
        await client.Fails("approve_dlls", request, "Symbolic links");
        File.WriteAllText(manifest, info);
        string signature = Path.Combine(local, "assemblies.sig");
        File.WriteAllText(signature, "native verification required");
        var signed = await client.Value("approve_dlls", check);
        Program.Check(signed.GetProperty("changes").GetArrayLength() == 2 &&
            signed.GetProperty("nativeVerification").GetArrayLength() == 1, "signed package stays with native verification");
        File.Delete(signature);
        var answerPrompt = client.OnConfirmation;
        client.OnConfirmation = async packet =>
        {
            await client.Send(new { jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId = client.sequence } });
            await client.Send(new { jsonrpc = "2.0", id = packet.GetProperty("id"), result = new { action = "accept", content = new { scope = "once" } } });
        };
        Program.Check((await client.Call("approve_dlls", request)).GetProperty("isError").GetBoolean(), "cancelled request discards a late acceptance");
        client.OnConfirmation = answerPrompt;
        Program.Check(File.ReadAllText(native) == original && !File.Exists(state), "declines and changed or invalid deployments leave both stores untouched");

        // Reuse the isolated sleeper so the Host sees a running client without opening the player's game.
        string exe = Path.Combine(game, Path.GetFileName(fixture.FileName));
        foreach (string file in Directory.EnumerateFiles(scratch, "Barotrauma*"))
            File.Copy(file, Path.Combine(game, Path.GetFileName(file)));
        using (var sleeper = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true })!)
        {
            try
            {
                Program.Check(await sleeper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) == "ready", "approval process fixture started");
                var pending = await client.Value("approve_dlls", request);
                Program.Check(pending.GetProperty("status").ValueEquals("PendingColdLaunch") && File.ReadAllText(native) == original &&
                    XElement.Load(state).Elements("Deployed").Count() == 4 && !XElement.Load(state).Elements("Assembly").Any(),
                    "running client defers exact versions without granting project trust");
                Program.Check((await client.Value("approve_dlls", check)).GetProperty("status").ValueEquals("PendingColdLaunch"),
                    "read-only check distinguishes pending approvals from missing consent");
            }
            finally { sleeper.StandardInput.Close(); if (!sleeper.WaitForExit(3000)) sleeper.Kill(); }
        }
        File.WriteAllBytes(exe, []);
        byte[] confirmed = File.ReadAllBytes(files[1]);
        File.AppendAllText(files[1], "changed after confirmation");
        client.OnConfirmation = async packet =>
        {
            string message = packet.GetProperty("params").GetProperty("message").GetString()!;
            Program.Check(message.Contains(files[1]) && !message.Contains(files[0]) && !message.Contains(files[2]) && !message.Contains(files[3]),
                "cold launch re-prompts only for a replaced pending DLL");
            await client.Send(new { jsonrpc = "2.0", id = packet.GetProperty("id"), result = new { action = "decline" } });
        };
        await client.Fails("launch_game", new { }, "not authorized");
        Program.Check(File.ReadAllText(native) == original, "stale pending receipt never approves replacement bytes");
        File.WriteAllBytes(files[1], confirmed);
        client.OnConfirmation = answerPrompt;
        using (var reopened = new HostClient(host, game, port))
        {
            await reopened.Handshake("2025-11-25", forms);
            await reopened.Call("launch_game");
        }
        Program.Check(files.All(Saved) && XElement.Load(native).Elements().Count() == 6 && !XElement.Load(state).HasElements,
            "cold launch after reconnect applies all four approved versions without a second prompt and preserves other approvals");

        int before = prompts;
        await client.Value("approve_dlls", request);
        Program.Check(prompts == before, "matching files never prompt");
        File.AppendAllText(files[1], "server-only external change");
        action = "decline";
        await client.Fails("launch_game", new { }, "not authorized");
        Program.Check(!Saved(files[1]), "cold launch stops before game activation when the user declines");
        action = "accept";
        await client.Call("launch_game");
        Program.Check(files.All(Saved) && prompts == before + 2, "cold launch asks once for a server-only change without a build");
        File.AppendAllText(files[0], "outside build");
        var approved = await client.Value("approve_dlls", request);
        Program.Check(approved.GetProperty("status").ValueEquals("Approved") && files.All(Saved) &&
            !XElement.Load(state).HasElements, "offline request immediately merges the user-confirmed DLL without launching or building");
    }
}
