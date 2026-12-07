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
        using var client = new HostClient(host, game, port);
        await client.Handshake("2025-11-25", new { elicitation = new { form = new { } } });
        Program.Check((await client.Value("game_status")).GetProperty("buildApprovalForm").GetBoolean(), "client advertises remote build approval");
        int prompts = 0;
        string action = "decline", scope = "仅信任本次构建";
        bool replaceBeforeAnswer = false;
        client.OnConfirmation = async packet =>
        {
            prompts++;
            var p = packet.GetProperty("params");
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
        Edit();
        action = "accept";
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
        await client.Call("launch_game");
        string key = dll.Replace(Path.DirectorySeparatorChar, '/');
        string Saved() => (string)XElement.Load(native).Elements().Single(e => (string?)e.Attribute("filePath") == key).Attribute("hash")!;
        Program.Check(Saved() == Convert.ToHexString(MD5.HashData(File.ReadAllBytes(dll))) &&
            XElement.Load(native).Elements().Any(e => (string?)e.Attribute("filePath") == "unrelated") &&
            !XElement.Load(state).HasElements, "cold launch merges only the approved version and retains unrelated entries");

        Edit();
        scope = "信任此项目后续构建的下列 DLL";
        await client.Value("build_mod", args);
        using var reopened = new HostClient(host, game, port);
        await reopened.Handshake("2025-06-18", new { elicitation = new { } });
        Edit();
        var renewed = await reopened.Value("build_mod", args);
        Program.Check(prompts == 6 && renewed.GetProperty("approval").GetString()!.Contains("Authorized"), "remembered project renews only its known DLL after Host restart");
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
        Program.Check(prompts == 7 && !File.ReadAllText(state).Contains("extra.dll"), "new deployed DLL requires fresh user consent on a trusted project");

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
