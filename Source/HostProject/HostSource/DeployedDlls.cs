using System.Security.Cryptography;
using System.Xml.Linq;

namespace BarotraumaMCP;

internal sealed partial class BuildTrust
{
    // The host discovers paths from enabled packages. No tool argument can supply a DLL or a hash.
    private IEnumerable<string> EnabledLists()
    {
        var config = XElement.Load(Paths.Within(game.Dir, "config_player.xml"));
        static IEnumerable<XElement> Children(XElement parent, string name) =>
            parent.Elements().Where(e => e.Name.LocalName.Equals(name, IgnoreCase));
        var packages = Children(config, "contentpackages").SingleOrDefault()
            ?? throw new InvalidDataException("Missing contentpackages in config_player.xml.");
        foreach (var entry in Children(packages, "corepackage").Concat(
            Children(packages, "regularpackages").SelectMany(e => Children(e, "package"))))
        {
            string raw = Attr(entry, "path") ?? throw new InvalidDataException("Missing enabled package path.");
            string list = Path.GetFullPath(raw.Replace('\\', '/'), game.Dir);
            string relative = Path.GetRelativePath(game.Dir, list);
            if (!Path.IsPathRooted(relative) && relative.Split(Path.DirectorySeparatorChar)[0] is "LocalMods" or "Content")
            {
                yield return Inside(list);
                continue;
            }

            // Steam libraries may be on a different volume. Only accept an installed workshop item's filelist.
            var folder = new FileInfo(list).Directory;
            if (folder?.Parent?.FullName.Replace('\\', '/') is not string parent ||
                !Path.GetFileName(list).Equals("filelist.xml", IgnoreCase) || !ulong.TryParse(folder.Name, out _) ||
                !(parent.EndsWith("/workshop/content/602960", IgnoreCase) || parent.EndsWith("/WorkshopMods/Installed", IgnoreCase)))
                throw new InvalidDataException("Unsupported enabled package path: " + list);
            string root = Path.GetPathRoot(list)!;
            yield return Paths.Within(root, Path.GetRelativePath(root, list));
        }
    }

    private sealed record Dll(string path, string status, string sha256, string md5, bool pending, bool pendingBuild);
    private sealed record Scan(int matched, List<Dll> changes, List<string> nativeVerification);

    private Scan ScanEnabled(XElement native, XElement state)
    {
        var approved = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in native.Elements())
        {
            if (Attr(entry, "filePath") is not { Length: > 0 } key || Attr(entry, "hash") is not { Length: > 0 } hash) continue;
            if (hash.Length is < 7 or > 32 || !hash.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid approval hash for " + key);
            approved[key] = hash;
        }

        int matched = 0;
        var changes = new List<Dll>();
        var signed = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string list in EnabledLists().Distinct())
        {
            string folder = Path.GetDirectoryName(list)!;
            if (File.Exists(Path.Combine(folder, "assemblies.sig")))
            {
                signed.Add(list);
                continue;
            }
            foreach (string path in Assemblies(folder, list))
            {
                if (!seen.Add(path)) continue;
                if (path.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
                    throw new InvalidDataException("Unsafe display characters in plugin path.");
                if (!File.Exists(path)) throw new FileNotFoundException("Missing enabled DLL: " + path);
                // Both digests must describe the same bytes even during concurrent deployment.
                byte[] bytes = File.ReadAllBytes(path);
                string md5 = Convert.ToHexString(MD5.HashData(bytes));
                bool Matches(string saved) => md5.StartsWith(saved, IgnoreCase);
                bool known = approved.TryGetValue(path.Replace(Path.DirectorySeparatorChar, '/'), out string? saved);
                if (known && Matches(saved!)) { matched++; continue; }
                string status = known ? "Modified" : approved.Values.Any(Matches) ? "Moved" : "New";
                string sha = Convert.ToHexString(SHA256.HashData(bytes));
                bool ExactVersion(XElement e) => (string?)e.Attribute("path") == path && (string?)e.Attribute("sha256") == sha;
                // A build receipt stays on its original validation path, even in a mixed request.
                bool build = state.Elements("Assembly").Any(e => ExactVersion(e) &&
                    (string?)e.Attribute("mod") == Path.GetFileName(folder) && game.ModDir(Path.GetFileName(folder)) == folder);
                changes.Add(new Dll(path, status, sha, md5, build || state.Elements("Deployed").Any(ExactVersion), build));
            }
        }
        return new Scan(matched, changes, signed);
    }

    internal async Task<object> ApproveDeployed(bool checkOnly, CancellationToken token)
    {
        string nativePath = Paths.Within(game.Dir, NativeFile), statePath = Paths.Within(game.Dir, StateFile);
        var state = Load(statePath, "BuildTrust");
        var scan = ScanEnabled(Load(nativePath, "ApprovedAssemblies"), state);
        object Report(string status) => new { status, formSupported = SupportsPrompt, scan.matched, scan.changes, scan.nativeVerification };
        string unchanged = scan.nativeVerification.Count == 0 ? "UpToDate" : "NativeVerification";
        if (checkOnly) return Report(scan.changes.Count == 0 ? unchanged :
            scan.changes.All(d => d.pending) ? "PendingColdLaunch" : "NeedsApproval");
        if (scan.changes.Count == 0 && !state.Elements("Deployed").Any()) return Report(unchanged);
        if (!SupportsPrompt) throw new InvalidOperationException("MCP form unavailable. Reconnect with form support or use native approval.");

        var ask = scan.changes.Where(d => !d.pending).ToArray();
        if (ask.Length > 0)
        {
            string message = $"是否允许 Barotrauma 在本机执行以下 {ask.Length} 个已部署的 DLL？仅信任列出的路径和版本，来源未经构建验证。\n" +
                string.Join("\n", ask.Select(d => $"{d.status}  {d.path}\nSHA-256 {d.sha256}"));
            if (await confirmation.Ask(message, token, allowRenewal: false) == null)
                throw new InvalidOperationException("DLLs not authorized. Retry with approve_dlls only on user request.");
        }

        // Never hold the file lock while the user is deciding. Re-enumerate the enabled manifests under it.
        using var guard = Lock();
        state = Load(Paths.Within(game.Dir, StateFile), "BuildTrust");
        var native = Load(Paths.Within(game.Dir, NativeFile), "ApprovedAssemblies");
        var current = ScanEnabled(native, state);
        if (!current.changes.SequenceEqual(scan.changes))
            throw new InvalidOperationException("Enabled DLLs or approvals changed during confirmation. Review again with approve_dlls.");
        token.ThrowIfCancellationRequested();
        bool running = game.Pids().Length != 0;
        bool hadPending = state.Elements("Deployed").Any();
        state.Elements("Deployed").Remove();
        var deployed = current.changes.Where(d => !d.pendingBuild).ToArray();
        foreach (var dll in deployed)
        {
            if (running)
                state.Add(new XElement("Deployed", new XAttribute("path", dll.path), new XAttribute("sha256", dll.sha256)));
            else
                MergeNative(native, dll.path, dll.md5);
        }
        token.ThrowIfCancellationRequested();
        if (!running && deployed.Length > 0)
        {
            if (game.Pids().Length != 0) throw new InvalidOperationException("Client started during DLL approval. Retry with approve_dlls.");
            Save(nativePath, native);
        }
        if (hadPending || (running && deployed.Length > 0)) Save(statePath, state);
        bool deferred = running || deployed.Length != current.changes.Count;
        return Report(current.changes.Count == 0 ? unchanged : deferred ? "PendingColdLaunch" : "Approved");
    }
}
