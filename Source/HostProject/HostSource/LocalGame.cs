using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace BarotraumaMCP;

internal sealed class LocalGame(bool server, string platform)
{
    internal LocalGame(bool server) : this(server, OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "Mac" : "Linux") { }
    internal string Platform => platform;
    internal string BinaryName => (server ? "DedicatedServer" : "Barotrauma") + (platform == "Windows" ? ".exe" : "");
    internal string PluginPath(string mod, string side) => Path.Combine(mod, "bin", platform, side, "BarotraumaMCP" + side + ".dll");
    internal string Dir
    {
        get
        {
            if (Environment.GetEnvironmentVariable("BAROTRAUMA_GAME_DIR") is { Length: > 0 } path) return Path.GetFullPath(path);
            foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
                for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
                    if (File.Exists(Path.Combine(d.FullName, server ? "DedicatedServer.dll" : "Barotrauma.dll")) && Directory.Exists(Path.Combine(d.FullName, "LocalMods"))) return d.FullName;
            throw new DirectoryNotFoundException("Set BAROTRAUMA_GAME_DIR to the directory containing the game executable and LocalMods.");
        }
    }

    internal int[] Pids()
    {
        var pids = new List<int>();
        string exe = Path.Combine(Dir, BinaryName);
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(BinaryName)))
        {
            using (process)
            {
                try { if (string.Equals(process.MainModule?.FileName, exe, platform == "Windows" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) pids.Add(process.Id); }
                catch (InvalidOperationException) { /* The process exited during enumeration. */ }
                catch (System.ComponentModel.Win32Exception) { /* No access to this process. */ }
            }
        }
        return pids.ToArray();
    }

    internal (string? Status, string Reason) DiagnoseOffline(bool running, Exception? error)
    {
        string reason = error?.Message ?? "not ready";
        if (!running || error is not IOException) return (null, reason);
        const string mod = "BarotraumaMCP";
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        static string? Attr(XElement e, string name) =>
            e.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(name, ignoreCase))?.Value;
        static IEnumerable<XElement> Children(XContainer? e, string name) =>
            e?.Elements().Where(c => c.Name.LocalName.Equals(name, ignoreCase)) ?? [];
        static XElement? ReadRoot(string path)
        {
            try { return XDocument.Load(path).Root; }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
        try
        {
            string dir = Dir, folder = Path.Combine(dir, "LocalMods", mod);
            string manifest = Path.Combine(folder, "filelist.xml");
            var config = ReadRoot(Path.Combine(dir, "config_player.xml"));
            var packages = Children(config, "contentpackages").FirstOrDefault();
            var regular = Children(packages, "regularpackages").FirstOrDefault();
            bool enabled = Children(regular, "package").Any(p =>
                string.Equals(Attr(p, "name"), mod, ignoreCase) ||
                (Attr(p, "path") is { Length: > 0 } path &&
                 Path.GetFullPath(path.Replace('\\', '/'), dir).Equals(manifest, ignoreCase)));
            if (!enabled) return ("Disabled", server ? "Enable BarotraumaMCP in this server installation's package list."
                : "BarotraumaMCP is disabled. Enable it in the game's Mods menu and apply the changes.");

            string dll = PluginPath(folder, server ? "Server" : "Client");
            if (!File.Exists(dll)) return ("Missing", "Missing plugin binary: " + dll);
            if (server) return ("Enabled", "DedicatedServer loads enabled packages without an approval window. " + reason);
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            var approvals = ReadRoot(Path.Combine(dir, "Data/approvedassemblies.xml"));
            foreach (var entry in approvals?.Elements() ?? [])
            {
                string? path = Attr(entry, "filePath"), saved = Attr(entry, "hash");
                if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(saved)) continue;
                if (saved.Length is < 7 or > 32 || !saved.All(Uri.IsHexDigit)) return (null, reason);
                hashes[path] = saved;
            }
            // Native Md5Hash accepts a 7-32 digit prefix, and approval paths are case-sensitive.
            if (File.Exists(Path.Combine(folder, "assemblies.sig"))) return (null, reason);
            // The client checks both target assemblies matching its platform.
            foreach (string side in new[] { "Client", "Server" })
            {
                string path = PluginPath(folder, side);
                if (!File.Exists(path)) return ("Missing", "Missing plugin binary: " + path);
                using var stream = File.OpenRead(path);
                string hash = Convert.ToHexString(MD5.HashData(stream));
                bool Matches(string saved) => hash.StartsWith(saved, ignoreCase);
                string status = hashes.TryGetValue(path.Replace(Path.DirectorySeparatorChar, '/'), out var previous) ? (Matches(previous) ? "Approved" : "Modified")
                    : (hashes.Values.Any(Matches) ? "Moved" : "New");
                if (status == "Approved") continue;
                string change = status switch { "Modified" => "has changed", "Moved" => "has moved", _ => "has not been approved" };
                return (status, $"{Path.GetFileName(path)} {change}. Use approve_dlls and cold restart via MCP, or confirm the plugin approval prompt in the game window.");
            }
            return ("Approved", reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            return (null, reason);
        }
    }

    internal async Task Launch(Func<Task>? beforeLaunch = null)
    {
        if (Pids().Length > 0) return;
        string exe = Path.Combine(Dir, BinaryName);
        if (!File.Exists(exe)) throw new FileNotFoundException("Missing game executable.", exe);
        if (!server && beforeLaunch != null)
        {
            await beforeLaunch();
            if (Pids().Length > 0) return;
        }
        if (platform == "Mac" && !server)
        {
            string app = Path.GetFullPath(Path.Combine(Dir, "../.."));
            if (!app.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Expected an installed Barotrauma.app.");
            var result = await Run("/usr/bin/open", ["-a", app], Dir, 15);
            if (result.exitCode != 0) throw new InvalidOperationException(result.output);
            return;
        }
        // A long-lived child must not inherit the MCP protocol streams.
        var info = new ProcessStartInfo(exe) { WorkingDirectory = Dir, UseShellExecute = platform == "Windows" };
        if (platform != "Windows")
        {
            info.FileName = "/bin/sh";
            foreach (string arg in new[] { "-c", "exec \"$@\" </dev/null >/dev/null 2>&1", "barotrauma", exe }) info.ArgumentList.Add(arg);
        }
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Failed to launch " + exe);
    }

    internal async Task Stop(int[] pids)
    {
        foreach (int pid in pids)
        {
            if (!Pids().Contains(pid)) continue;
            if (platform == "Windows")
            {
                using var process = Process.GetProcessById(pid);
                if (!process.CloseMainWindow() && !process.HasExited)
                    throw new InvalidOperationException("No main window accepted the close request. Use the server console's quit command.");
            }
            else
            {
                var quit = platform == "Mac" && !server
                    ? await Run("/usr/bin/osascript", ["-l", "JavaScript", "-e",
                        $"ObjC.import('AppKit'); $.NSRunningApplication.runningApplicationWithProcessIdentifier({pid}).terminate"], Dir, 10)
                    : await Run("/bin/kill", ["-TERM", pid.ToString()], Dir, 10);
                if (quit.exitCode != 0 && Pids().Contains(pid)) throw new InvalidOperationException("Quit request failed: " + quit.output);
            }
        }
        await WaitForExit(pids);
    }

    internal async Task WaitForExit(int[] pids)
    {
        var timer = Stopwatch.StartNew();
        while (Pids().Intersect(pids).Any())
        {
            if (timer.Elapsed.TotalSeconds >= 20) throw new TimeoutException("Game did not exit within 20 seconds. Check for a quit dialog.");
            await Task.Delay(200);
        }
    }

    internal object Crash(JsonElement a)
    {
        int limit = a.Int("limit", 3, 1, 10), max = a.Int("max_chars", 12000, 1, 65536);
        return new DirectoryInfo(Dir).EnumerateFiles(server ? "servercrashreport*.log" : "crashreport*.log").Where(f => f.LinkTarget == null)
            .OrderByDescending(f => f.LastWriteTimeUtc).Take(limit).Select(file =>
            {
                using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                char[] chars = new char[max + 1];
                int n = reader.ReadBlock(chars);
                return new { path = file.FullName, modifiedUtc = file.LastWriteTimeUtc, truncated = n > max, text = new string(chars, 0, Math.Min(n, max)) };
            }).ToArray();
    }

    internal string ModDir(string mod)
    {
        if (mod != Path.GetFileName(mod) || mod.Contains('\\')) throw new ArgumentException("mod must be one folder name under LocalMods.");
        return Paths.Within(Dir, "LocalMods/" + mod);
    }

    internal string Project(string folder, JsonElement a)
    {
        if (a.TryGetProperty("project", out _))
        {
            string path = Paths.Within(folder, a.Text("project"));
            return File.Exists(path) && Path.GetExtension(path).ToLowerInvariant() is (".csproj" or ".sln" or ".slnf") ? path :
                throw new ArgumentException("Expected an existing .csproj, .sln or .slnf inside the target mod.");
        }
        IEnumerable<string> Projects(DirectoryInfo dir)
        {
            foreach (var f in dir.EnumerateFiles("*.csproj")) if (f.LinkTarget == null) yield return f.FullName;
            foreach (var child in dir.EnumerateDirectories())
                if (child.LinkTarget == null && child.Name is not ("obj" or "bin" or ".git" or ".codegraph"))
                    foreach (string file in Projects(child)) yield return file;
        }
        var files = Projects(new DirectoryInfo(folder)).Take(2).ToArray();
        return files.Length == 1 ? files[0] : throw new ArgumentException("Specify project relative to the mod. Found " + (files.Length == 0 ? "no projects." : "multiple projects."));
    }

    internal static Task<CommandResult> Build(string project, string configuration, string? receiptTargets = null) =>
        Run(Environment.ProcessPath ?? "dotnet", ["build", project, "--configuration", configuration, "-p:NuGetAudit=false", "--disable-build-servers", "-m:1", "--nologo"],
            Path.GetDirectoryName(project)!, 120, receiptTargets);

    internal sealed record CommandResult(int exitCode, long elapsedMs, string output, bool timedOut)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? approval { get; init; }
    }

    private static async Task<CommandResult> Run(string exe, string[] arguments, string folder, int seconds, string? receiptTargets = null)
    {
        var info = new ProcessStartInfo(exe) { WorkingDirectory = folder, RedirectStandardError = true, RedirectStandardOutput = true,
            RedirectStandardInput = true, UseShellExecute = false };
        if (receiptTargets != null) info.Environment["AfterMicrosoftNETSdkTargets"] = receiptTargets;
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        var timer = Stopwatch.StartNew();
        using var p = Process.Start(info) ?? throw new InvalidOperationException("Failed to start " + exe);
        p.StandardInput.Close();
        var output = new StringBuilder();
        async Task Drain(StreamReader reader)
        {
            char[] chunk = new char[2048];
            int n;
            while ((n = await reader.ReadAsync(chunk)) != 0)
                lock (output)
                {
                    output.Append(chunk, 0, n);
                    if (output.Length > 12000) output.Remove(0, output.Length - 12000);
                }
        }
        var drains = Task.WhenAll(Drain(p.StandardOutput), Drain(p.StandardError));
        bool timeout = false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { await Task.WhenAll(p.WaitForExitAsync(deadline.Token), drains.WaitAsync(deadline.Token)); }
        catch (OperationCanceledException)
        {
            timeout = true;
            if (!p.HasExited) p.Kill(entireProcessTree: true);
            await p.WaitForExitAsync();
        }
        lock (output) return new(p.ExitCode, timer.ElapsedMilliseconds, output.ToString(), timeout);
    }
}
