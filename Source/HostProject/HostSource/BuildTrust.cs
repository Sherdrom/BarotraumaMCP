using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace BarotraumaMCP;

internal sealed partial class BuildTrust(LocalGame game, UserConfirmation confirmation)
{
    // Hash the compiler's intermediate DLL, before a project's deployment targets copy it.
    private const string Collect = """
        <Project><Target Name="_BarotraumaMcpRecordOutput" AfterTargets="CoreCompile" Condition="'@(IntermediateAssembly)' != ''">
          <GetFileHash Files="@(IntermediateAssembly)" Condition="Exists('%(IntermediateAssembly.FullPath)')">
            <Output TaskParameter="Items" ItemName="_BarotraumaCompiled" />
          </GetFileHash>
          <WriteLinesToFile File="$(MSBuildThisFileDirectory)outputs" Lines="@(_BarotraumaCompiled->'$(MSBuildProjectFullPath)|%(FileHash)')" />
        </Target></Project>
        """;
    internal bool SupportsPrompt => confirmation.Supported;
    private const string Authorized = "Authorized for the next client cold launch.";
    // Let a user retry a declined or interrupted confirmation on an incremental build of the same bytes.
    private readonly Dictionary<(string project, string path), string> unconfirmed = new();
    private const string StateFile = "Data/barotraumamcp-build-trust.xml";
    private const string NativeFile = "Data/approvedassemblies.xml";
    [Flags]
    private enum Platforms { Windows = 1, Linux = 2, Mac = 4, Any = Windows | Linux | Mac }
    private static readonly StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;

    private static string? Attr(XElement e, string key) =>
        e.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(key, IgnoreCase))?.Value;

    private string Inside(string absolute)
    {
        string relative = Path.GetRelativePath(game.Dir, absolute);
        if (relative.Split('/', '\\').Any(p => p.Any(char.IsControl) || (OperatingSystem.IsWindows() && p.Contains(':'))))
            throw new ArgumentException("Invalid path in build approval.");
        return Paths.Within(game.Dir, relative);
    }

    private IEnumerable<string> Assemblies(string folder, string? enabledList = null)
    {
        string Resolve(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) throw new InvalidDataException("Missing plugin path in " + folder);
            raw = raw.Replace('\\', '/');
            string path = raw.StartsWith("%ModDir%/", IgnoreCase) ? raw[9..] :
                Path.GetRelativePath(folder, Path.GetFullPath(raw, game.Dir));
            if (path.Split('/', '\\').Any(part => Path.IsPathRooted(part) || (OperatingSystem.IsWindows() && part.Contains(':'))))
                throw new ArgumentException("Expected a path inside the mod.");
            string resolved = Paths.Within(folder, path);
            return enabledList == null ? Inside(resolved) : resolved;
        }
        string list = enabledList ?? Inside(Path.Combine(folder, "filelist.xml"));
        if ((enabledList == null && !File.Exists(list)) || File.Exists(Path.Combine(folder, "assemblies.sig"))) yield break;
        foreach (var plugin in XDocument.Load(list).Root!.Elements().Where(e => e.Name.LocalName.Equals("PluginInfo", IgnoreCase)))
        {
            string manifest = Resolve(Attr(plugin, "file"));
            foreach (var entry in XDocument.Load(manifest).Root!.Elements())
            {
                if (!entry.Name.LocalName.Equals("MainAssemblyInfo", IgnoreCase) &&
                    !entry.Name.LocalName.Equals("ExtraAssemblyInfo", IgnoreCase)) continue;
                if (Attr(entry, "platforms") is { Length: > 0 } value)
                {
                    if (!Enum.TryParse<Platforms>(value, true, out var platforms) || (platforms & ~Platforms.Any) != 0)
                        throw new InvalidDataException("Unknown platform in " + manifest);
                    if (!platforms.HasFlag(Enum.Parse<Platforms>(game.Platform))) continue;
                }
                string dll = Resolve(Attr(entry, "assemblypath"));
                if (dll.EndsWith(".dll", IgnoreCase)) yield return dll;
            }
        }
    }

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    internal async Task<LocalGame.CommandResult> Build(string folder, string project, string configuration, CancellationToken token)
    {
        if (!confirmation.Supported || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AfterMicrosoftNETSdkTargets")))
            return await LocalGame.Build(project, configuration);

        Dictionary<string, string?> before;
        try
        {
            Inside(project);
            before = Assemblies(folder).Distinct().ToDictionary(p => p, p => File.Exists(p) ? Hash(p) : null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or ArgumentException or UnauthorizedAccessException)
        {
            var plain = await LocalGame.Build(project, configuration);
            return plain with { approval = "Native approval: " + ex.Message };
        }
        if (before.Count == 0) return await LocalGame.Build(project, configuration);

        var temp = Directory.CreateTempSubdirectory("baro-build-");
        try
        {
            string hook = Path.Combine(temp.FullName, "collect.targets");
            File.WriteAllText(hook, Collect);
            var result = await LocalGame.Build(project, configuration, hook);
            if (result.timedOut || result.exitCode != 0) return result;
            try
            {
                token.ThrowIfCancellationRequested();
                string report = Path.Combine(temp.FullName, "outputs");
                if (!File.Exists(report)) return result;
                var produced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string row in File.ReadLines(report))
                {
                    int split = row.LastIndexOf('|');
                    if (split <= 0) continue;
                    string relative = Path.GetRelativePath(folder, row[..split]);
                    if (relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative)) continue;
                    Inside(Paths.Within(folder, relative));
                    produced.Add(row[(split + 1)..]);
                }
                var changed = Assemblies(folder).Distinct().Where(File.Exists).Select(path => (path, hash: Hash(path)))
                    .Where(x => produced.Contains(x.hash) && (before.GetValueOrDefault(x.path) != x.hash ||
                        unconfirmed.GetValueOrDefault((project, x.path)) == x.hash))
                    .ToDictionary(x => x.path, x => x.hash);
                if (changed.Count == 0) return result;
                var native = Load(Paths.Within(game.Dir, NativeFile), "ApprovedAssemblies");
                foreach (string dll in changed.Keys.ToArray())
                {
                    string key = dll.Replace(Path.DirectorySeparatorChar, '/');
                    var last = native.Elements().LastOrDefault(e => Attr(e, "filePath") == key);
                    if (last != null && Attr(last, "hash") is { Length: >= 7 and <= 32 } saved && saved.All(Uri.IsHexDigit))
                    {
                        using var file = File.OpenRead(dll);
                        if (Convert.ToHexString(MD5.HashData(file)).StartsWith(saved, IgnoreCase))
                        {
                            changed.Remove(dll);
                            unconfirmed.Remove((project, dll));
                            continue;
                        }
                    }
                    unconfirmed[(project, dll)] = changed[dll];
                }
                if (changed.Count == 0) return result;
                string approval = await Confirm(folder, project, changed, token);
                if (approval == Authorized)
                    foreach (string dll in changed.Keys) unconfirmed.Remove((project, dll));
                return result with { approval = approval };
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or ArgumentException or UnauthorizedAccessException)
            { return result with { approval = "Native approval: " + ex.Message }; }
        }
        finally { temp.Delete(true); }
    }

    private static XElement Load(string path, string root)
    {
        if (!File.Exists(path)) return new XElement(root);
        var xml = XElement.Load(path, LoadOptions.PreserveWhitespace);
        return xml.Name == root ? xml : throw new InvalidDataException("Unexpected root in " + path);
    }

    private static void Save(string path, XElement data)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) data.Save(file);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    private FileStream Lock()
    {
        string path = Paths.Within(game.Dir, StateFile + ".lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    private async Task<string> Confirm(string folder, string project, Dictionary<string, string> changed, CancellationToken token)
    {
        string statePath = Paths.Within(game.Dir, StateFile);
        XElement state = Load(statePath, "BuildTrust");
        bool Trusted(XElement data, string dll) => data.Elements("Assembly").Any(e =>
            (string?)e.Attribute("project") == project && (string?)e.Attribute("path") == dll && (string?)e.Attribute("renew") == "true");
        bool ask = changed.Keys.Any(dll => !Trusted(state, dll));
        string? choice = null;
        if (ask)
        {
            string message = $"是否允许 Barotrauma 执行模组 {Path.GetFileName(folder)} 的本机编译产物？\n项目：{project}\n" +
                string.Join("\n", changed.Select(p => $"{Path.GetRelativePath(folder, p.Key)}  SHA-256 {p.Value}"));
            choice = await confirmation.Ask(message, token);
            if (choice == null) return "Not authorized. Use approve_dlls to request confirmation again.";
        }
        using var guard = Lock();
        state = Load(statePath, "BuildTrust");
        var declared = Assemblies(folder).ToHashSet();
        foreach (var (path, sha) in changed)
        {
            if (!declared.Contains(path) || !File.Exists(path) || Hash(path) != sha) return "Build output changed. Review with approve_dlls.";
            if (!ask && !Trusted(state, path)) return "Project trust was revoked. Review with approve_dlls.";
            var entry = state.Elements("Assembly").SingleOrDefault(e => (string?)e.Attribute("project") == project && (string?)e.Attribute("path") == path);
            if (entry == null)
            {
                entry = new XElement("Assembly", new XAttribute("project", project), new XAttribute("mod", Path.GetFileName(folder)), new XAttribute("path", path));
                state.Add(entry);
            }
            if (choice == UserConfirmation.Always) entry.SetAttributeValue("renew", "true");
            entry.SetAttributeValue("sha256", sha);
        }
        token.ThrowIfCancellationRequested();
        Save(statePath, state);
        return Authorized;
    }

    internal bool HasPendingApproval(string folder)
    {
        if (!confirmation.Supported) return false;
        var state = Load(Paths.Within(game.Dir, StateFile), "BuildTrust");
        var receipts = state.Elements("Assembly").Where(e => (string?)e.Attribute("mod") == Path.GetFileName(folder))
            .Concat(state.Elements("Deployed")).Where(e => e.Attribute("sha256") != null).ToArray();
        return receipts.Length > 0 && Assemblies(folder).Any(path =>
            receipts.Any(e => (string?)e.Attribute("path") == path && File.Exists(path) && Hash(path) == (string?)e.Attribute("sha256")));
    }

    internal async Task BeforeClientLaunch(CancellationToken token)
    {
        if (!confirmation.Supported) return;
        token.ThrowIfCancellationRequested();
        ApplyPending();
        if (File.Exists(Paths.Within(game.Dir, "config_player.xml"))) await ApproveDeployed(false, token);
        token.ThrowIfCancellationRequested();
    }

    private static bool MergeNative(XElement native, string path, string md5)
    {
        string key = path.Replace(Path.DirectorySeparatorChar, '/');
        var existing = native.Elements().Where(e => Attr(e, "filePath") == key).ToArray();
        if (existing.Length != 0 && existing.All(e => md5.Equals(Attr(e, "hash"), IgnoreCase))) return false;
        foreach (var old in existing) old.Remove();
        native.Add(new XElement("ApprovedAssembly", new XAttribute("filePath", key), new XAttribute("hash", md5)));
        return true;
    }

    private void ApplyPending()
    {
        string statePath = Paths.Within(game.Dir, StateFile);
        if (!File.Exists(statePath)) return;
        using var guard = Lock();
        var state = Load(statePath, "BuildTrust");
        var pending = state.Elements("Assembly").Where(e => e.Attribute("sha256") != null).ToArray();
        if (pending.Length == 0 || game.Pids().Length != 0) return;
        string nativePath = Paths.Within(game.Dir, NativeFile);
        var native = Load(nativePath, "ApprovedAssemblies");
        bool dirty = false;
        foreach (var entry in pending)
        {
            string folder = game.ModDir((string?)entry.Attribute("mod") ?? throw new InvalidDataException("Missing mod in " + statePath));
            string path = (string?)entry.Attribute("path") ?? throw new InvalidDataException("Missing DLL path in " + statePath);
            if (Assemblies(folder).Contains(path) && File.Exists(path))
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (Convert.ToHexString(SHA256.HashData(bytes)) == (string?)entry.Attribute("sha256"))
                {
                    dirty |= MergeNative(native, path, Convert.ToHexString(MD5.HashData(bytes)));
                }
            }
            entry.Attribute("sha256")!.Remove();
            if (entry.Attribute("renew") == null) entry.Remove();
        }
        if (game.Pids().Length != 0) return;
        if (dirty) Save(nativePath, native);
        Save(statePath, state);
    }
}
