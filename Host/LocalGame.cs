using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace BarotraumaMCP;

internal sealed class LocalGame
{
    internal string Dir
    {
        get
        {
            if (Environment.GetEnvironmentVariable("BAROTRAUMA_GAME_DIR") is { Length: > 0 } path) return Path.GetFullPath(path);
            foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
                for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
                    if (File.Exists(Path.Combine(d.FullName, "Barotrauma.dll")) && Directory.Exists(Path.Combine(d.FullName, "LocalMods"))) return d.FullName;
            throw new DirectoryNotFoundException("Set BAROTRAUMA_GAME_DIR to Barotrauma.app/Contents/MacOS.");
        }
    }

    internal int[] Pids()
    {
        var pids = new List<int>();
        string exe = Path.Combine(Dir, "Barotrauma");
        foreach (var process in Process.GetProcessesByName("Barotrauma"))
        {
            using (process)
            {
                try { if (process.MainModule?.FileName == exe) pids.Add(process.Id); }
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
            if (!enabled) return ("Disabled", "BarotraumaMCP is disabled. Enable it in the game's Mods menu and apply the changes.");

            string dll = Path.Combine(folder, "bin/Mac/Client/BarotraumaMCPClient.dll");
            using var stream = File.OpenRead(dll);
            string hash = Convert.ToHexString(MD5.HashData(stream));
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
            bool Matches(string saved) => hash.StartsWith(saved, ignoreCase);
            string status = hashes.TryGetValue(dll, out var previous)
                ? (Matches(previous) ? "Approved" : "Modified")
                : (hashes.Values.Any(Matches) ? "Moved" : "New");
            // A valid package signature exempts the plugin from the game's approval prompt.
            if (status == "Approved" || File.Exists(Path.Combine(folder, "assemblies.sig"))) return (status, reason);
            string change = status switch { "Modified" => "has changed", "Moved" => "has moved", _ => "has not been approved" };
            return (status, $"BarotraumaMCPClient.dll {change}. Confirm the plugin approval prompt in the game window.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            return (null, reason);
        }
    }

    internal async Task Launch()
    {
        if (Pids().Length > 0) return;
        string app = Path.GetFullPath(Path.Combine(Dir, "../.."));
        if (!app.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(Dir, "Barotrauma")))
            throw new InvalidOperationException("Missing Barotrauma.app executable in configured game directory.");
        // Provide Barotrauma's Steam AppID so SteamAPI_Init succeeds when launching the .app directly.
        var result = await Run("/usr/bin/open", ["--env", "SteamAppId=602960", "-a", app], Dir, 15);
        if (result.exitCode != 0) throw new InvalidOperationException(result.output);
    }

    internal async Task Stop()
    {
        foreach (int pid in Pids())
        {
            // AppKit sends a normal quit event to this exact application process.
            var quit = await Run("/usr/bin/osascript", ["-l", "JavaScript", "-e",
                $"ObjC.import('AppKit'); $.NSRunningApplication.runningApplicationWithProcessIdentifier({pid}).terminate"], Dir, 10);
            if (quit.exitCode != 0) throw new InvalidOperationException("Quit request failed: " + quit.output);
        }
        var timer = Stopwatch.StartNew();
        while (Pids().Length > 0)
        {
            if (timer.Elapsed.TotalSeconds >= 20) throw new TimeoutException("Game did not exit within 20 seconds. Check for a quit dialog.");
            await Task.Delay(200);
        }
    }

    internal object Crash(JsonElement a)
    {
        int limit = a.Int("limit", 3, 1, 10), max = a.Int("max_chars", 12000, 1, 65536);
        return new DirectoryInfo(Dir).EnumerateFiles("crashreport*.log").Where(f => f.LinkTarget == null)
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
            return path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path :
                throw new ArgumentException("Expected an existing .csproj inside the target mod.");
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

    internal static Task<CommandResult> Build(string project, string configuration) =>
        Run(Environment.ProcessPath ?? "dotnet", ["build", project, "--configuration", configuration, "-p:NuGetAudit=false", "--disable-build-servers", "-m:1", "--nologo"],
            Path.GetDirectoryName(project)!, 120);

    internal sealed record CommandResult(int exitCode, long elapsedMs, string output, bool timedOut);

    private static async Task<CommandResult> Run(string exe, string[] arguments, string folder, int seconds)
    {
        var info = new ProcessStartInfo(exe) { WorkingDirectory = folder, RedirectStandardError = true, RedirectStandardOutput = true,
            RedirectStandardInput = true, UseShellExecute = false };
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
