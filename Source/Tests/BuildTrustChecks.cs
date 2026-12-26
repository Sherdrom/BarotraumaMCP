using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace Smoke;

internal sealed partial class HostClient
{
    private Func<JsonElement, Task>? OnConfirmation { get; set; }

    internal static async Task CheckBuildTrust(string host, string scratch, int port)
    {
        string game = Directory.CreateDirectory(Path.Combine(scratch, "approval-game")).FullName;
        string mod = Directory.CreateDirectory(Path.Combine(game, "LocalMods", "Example")).FullName;
        string data = Directory.CreateDirectory(Path.Combine(game, "Data")).FullName;
        string native = Path.Combine(data, "approvedassemblies.xml"), state = Path.Combine(data, "barotraumamcp-build-trust.xml");
        string project = Path.Combine(mod, "Example.csproj"), source = Path.Combine(mod, "Example.cs");
        string manifest = Path.Combine(mod, "PluginInfo.xml");
        string dll = Path.Combine(mod, "bin", "Debug", "net8.0", "Example.dll");
        File.WriteAllText(project, "<Project Sdk='Microsoft.NET.Sdk'><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(mod, "filelist.xml"), "<contentpackage><PluginInfo file='%ModDir%/PluginInfo.xml'/></contentpackage>");
        File.WriteAllText(manifest, "<PluginInfos><MainAssemblyInfo assemblypath='%ModDir%/bin/Debug/net8.0/Example.dll'/></PluginInfos>");
        const string original = "<ApprovedAssemblies><ApprovedAssembly filePath='unrelated' hash='1234567'/></ApprovedAssemblies>";
        File.WriteAllText(native, original);
        // This is an isolated, non-executable placeholder. The launch preflight runs before OS activation.
        File.WriteAllBytes(Path.Combine(game, OperatingSystem.IsWindows() ? "Barotrauma.exe" : "Barotrauma"), []);
        var args = new { mod = "Example" };
        int revision = 0;
        void Edit() => File.WriteAllText(source, $"public class Example {{ public const int Version = {++revision}; }}");
        async Task CheckSupport(string version, object capabilities, bool expected)
        {
            using var probe = new HostClient(host, game, port);
            await probe.Handshake(version, capabilities);
            Program.Check((await probe.Value("game_status")).GetProperty("buildApprovalForm").GetBoolean() == expected,
                $"{version} form support {expected} for {JsonSerializer.Serialize(capabilities)}");
        }
        foreach (string version in new[] { "2025-06-18", "2025-11-25" })
        {
            await CheckSupport(version, new { elicitation = new { } }, true);
            await CheckSupport(version, new { elicitation = new { form = new { } } }, true);
            await CheckSupport(version, new { elicitation = new { url = new { } } }, false);
            await CheckSupport(version, new { elicitation = new { form = true } }, false);
            await CheckSupport(version, new { }, false);
        }
        var codex = new { elicitation = new { form = new { }, url = new { } } };
        await CheckSupport("2025-03-26", codex, false);
        await CheckSupport("2024-11-05", codex, false);
        using var client = new HostClient(host, game, port);
        await client.Handshake("2025-06-18", codex);
        Program.Check((await client.Value("game_status")).GetProperty("buildApprovalForm").GetBoolean(), "Codex form and URL handshake enables build approval");
        int prompts = 0;
        string action = "decline";
        string? scope = "once";
        bool replaceBeforeAnswer = false;
        client.OnConfirmation = async packet =>
        {
            prompts++;
            var p = packet.GetProperty("params");
            var schema = p.GetProperty("requestedSchema");
            var field = schema.GetProperty("properties").GetProperty("scope");
            Program.Check(schema.GetProperty("required").EnumerateArray().Single().ValueEquals("scope") &&
                field.GetProperty("enum").EnumerateArray().Select(x => x.GetString()).SequenceEqual(["once", "always"]) &&
                field.GetProperty("enumNames").EnumerateArray().Select(x => x.GetString()).SequenceEqual(["仅信任本次构建", "信任此项目后续构建的下列 DLL"]) &&
                !field.TryGetProperty("default", out _), "stable scope values with Chinese labels and no default");
            Program.Check(p.GetProperty("message").GetString()!.Contains(project) &&
                p.GetProperty("message").GetString()!.Contains(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll)))),
                "confirmation shows the build project and exact SHA-256");
            if (replaceBeforeAnswer) File.WriteAllBytes(dll, [1, 2, 3]);
            await client.Send(new { jsonrpc = "2.0", id = "unrelated", result = new { action = "accept", content = new { scope } } });
            await client.Send(new { jsonrpc = "2.0", id = packet.GetProperty("id"), result = new { action, content = new { scope } } });
        };
        Edit();
        foreach (string reply in new[] { "decline", "cancel" })
        {
            action = reply;
            var result = await client.Value("build_mod", args);
            Program.Check(result.GetProperty("exitCode").GetInt32() == 0 && result.GetProperty("approval").GetString()!.Contains("Not authorized") &&
                !File.Exists(state) && File.ReadAllText(native) == original, reply + " and unrelated response cannot grant trust");
        }
        action = "accept";
        foreach (string? invalid in new string?[] { null, "approve", "信任此项目后续构建的下列 DLL" })
        {
            scope = invalid;
            var result = await client.Value("build_mod", args);
            Program.Check(result.GetProperty("approval").GetString()!.Contains("Not authorized") &&
                !File.Exists(state) && File.ReadAllText(native) == original, "accept without a valid scope cannot grant trust");
        }
        scope = "once";
        Edit();
        replaceBeforeAnswer = true;
        await client.Value("build_mod", args);
        Program.Check(!File.Exists(state), "changed DLL while user decides cannot receive a receipt");
        replaceBeforeAnswer = false;
        Edit();
        await client.Value("build_mod", args);
        Program.Check(File.Exists(state) && File.ReadAllText(native) == original, "one-time confirmation defers native approval until cold launch");
        File.WriteAllBytes(dll, [3, 2, 1]);
        await client.Call("launch_game");
        Program.Check(File.ReadAllText(native) == original && !XElement.Load(state).HasElements, "cold launch rejects replaced bytes and consumes stale one-time receipt");

        Edit();
        await client.Value("build_mod", args);
        string config = Path.Combine(game, "config_player.xml");
        File.WriteAllText(config, "<config><contentpackages><regularpackages><package path='LocalMods/Example/filelist.xml'/></regularpackages></contentpackages></config>");
        string extraPath = Path.Combine(mod, "external.dll");
        File.WriteAllBytes(extraPath, [3, 4, 5]);
        string oneDll = File.ReadAllText(manifest);
        File.WriteAllText(manifest, oneDll.Replace("</PluginInfos>", "<ExtraAssemblyInfo assemblypath='%ModDir%/external.dll'/></PluginInfos>"));
        var buildPrompt = client.OnConfirmation;
        client.OnConfirmation = async packet =>
        {
            string message = packet.GetProperty("params").GetProperty("message").GetString()!;
            Program.Check(message.Contains(extraPath) && !message.Contains(dll), "mixed request excludes an already confirmed build");
            await client.Send(new { jsonrpc = "2.0", id = packet.GetProperty("id"), result = new { action = "accept", content = new { scope = "once" } } });
        };
        var mixed = await client.Value("approve_dlls", new { action = "request" });
        Program.Check(mixed.GetProperty("status").ValueEquals("PendingColdLaunch") && File.ReadAllText(native).Contains("external.dll") &&
            !File.ReadAllText(native).Contains("Example.dll") && XElement.Load(state).Elements("Assembly").Count() == 1,
            "offline external approval preserves pending build receipt and its cold launch validation");
        client.OnConfirmation = buildPrompt;
        await client.Call("launch_game");
        File.WriteAllText(manifest, oneDll);
        File.Delete(config);
        string key = dll.Replace(Path.DirectorySeparatorChar, '/');
        string Saved() => (string)XElement.Load(native).Elements().Single(e => (string?)e.Attribute("filePath") == key).Attribute("hash")!;
        Program.Check(Saved() == Convert.ToHexString(MD5.HashData(File.ReadAllBytes(dll))) &&
            XElement.Load(native).Elements().Any(e => (string?)e.Attribute("filePath") == "unrelated") &&
            !XElement.Load(state).HasElements, "cold launch merges only the approved version and retains unrelated entries");

        Edit();
        scope = "always";
        await client.Value("build_mod", args);
        int beforeRenewal = prompts;
        using var reopened = new HostClient(host, game, port);
        await reopened.Handshake("2025-06-18", new { elicitation = new { } });
        Edit();
        var renewed = await reopened.Value("build_mod", args);
        Program.Check(prompts == beforeRenewal && renewed.GetProperty("approval").GetString()!.Contains("Authorized"), "remembered project renews only its known DLL after Host restart");
        await reopened.Call("launch_game");
        Program.Check(Saved() == Convert.ToHexString(MD5.HashData(File.ReadAllBytes(dll))), "renewal uses current compiled bytes");

        string extra = Path.Combine(mod, "extra.dll");
        File.WriteAllBytes(extra, [0, 1, 2]);
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("</PluginInfos>", "<ExtraAssemblyInfo assemblypath='%ModDir%/extra.dll'/></PluginInfos>"));
        Edit();
        await reopened.Value("build_mod", args);
        Program.Check(!File.ReadAllText(state).Contains("extra.dll"), "unrelated DLL in the manifest is excluded from build receipts");
        File.WriteAllText(project, File.ReadAllText(project).Replace("</Project>",
            "<Target Name='DeployExtra' AfterTargets='Build'><Copy SourceFiles='$(TargetPath)' DestinationFiles='$(MSBuildProjectDirectory)/extra.dll'/></Target></Project>"));
        action = "decline";
        Edit();
        await client.Value("build_mod", args);
        Program.Check(prompts == beforeRenewal + 1 && !File.ReadAllText(state).Contains("extra.dll"), "new deployed DLL requires fresh user consent on a trusted project");

        File.AppendAllText(project, "invalid XML");
        string prior = File.ReadAllText(state);
        var failure = await reopened.Call("build_mod", args);
        Program.Check(failure.GetProperty("isError").GetBoolean() && File.ReadAllText(state) == prior, "failed build cannot renew an authorization");
        File.WriteAllText(project, File.ReadAllText(project).Replace("invalid XML", ""));
        Edit();
        using var unsupported = new HostClient(host, game, port);
        await unsupported.Handshake("2025-11-25", new { elicitation = new { url = new { } } });
        Program.Check(!(await unsupported.Value("game_status")).GetProperty("buildApprovalForm").GetBoolean(), "status identifies clients without form support");
        await unsupported.Value("build_mod", args);
        await unsupported.Call("launch_game");
        Program.Check(File.ReadAllText(state) == prior, "URL-only client leaves approval to the game");
    }
}
