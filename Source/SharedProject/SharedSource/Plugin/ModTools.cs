using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Barotrauma;
using Barotrauma.Plugins;

namespace BarotraumaMCP;

internal static class ModTools
{
    // The 1.15 loader exposes its registry internally. Use public PluginInfoFile lifecycle methods for mutations.
    private static readonly PropertyInfo Registry = typeof(PluginInfoFile).Assembly.GetType("Barotrauma.Plugins.PluginLoader", true)!
        .GetProperty("LoadedPlugins", BindingFlags.Static | BindingFlags.NonPublic)!;

    private static IEnumerable<(PluginInfoFile File, Assembly Assembly)> Loaded()
    {
        foreach (var row in (IEnumerable)Registry.GetValue(null)!)
        {
            var t = row.GetType();
            yield return ((PluginInfoFile)t.GetProperty("Info")!.GetValue(row)!, (Assembly)t.GetProperty("Assembly")!.GetValue(row)!);
        }
    }

    internal static object List() => new
    {
        packages = ContentPackageManager.EnabledPackages.All.Select((p, order) => new
            { order, name = p.Name, path = p.Path, core = p is CorePackage }).ToArray(),
        plugins = Loaded().Select(p => new { package = p.File.ContentPackage.Name, path = Path.GetFullPath(p.File.ContentPackage.Dir),
            assembly = p.Assembly.GetName().Name, unloadable = p.Assembly != typeof(Plugin).Assembly && p.Assembly.IsCollectible }).ToArray()
    };

    internal static object Change(string action, string mod, string workspace, ConsoleLog logs)
    {
        if (!Plugin.AtMenu) throw new ApiError(409, "Return to the main menu or server lobby first.");
        var matches = ContentPackageManager.EnabledPackages.All.Where(p =>
            p.Name.Equals(mod, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(Path.GetFullPath(p.Dir)).Equals(mod, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1) throw new ApiError(400, "Expected exactly one enabled package matching " + mod);
        var package = matches[0];
        if (Path.GetFullPath(package.Dir) == workspace || package.Name.Equals("BarotraumaMCP", StringComparison.OrdinalIgnoreCase))
            throw new ApiError(403, "Cannot reload BarotraumaMCP itself.");
        var file = package.Files.OfType<PluginInfoFile>().SingleOrDefault() ?? throw new ApiError(400, "Package has no native PluginInfoFile.");
        long since = logs.Latest;
        if (action == "plugin_unload") return Unload(file);
        if ((bool)Registry.DeclaringType!.GetMethod("IsPluginFileUnloading")!.Invoke(null, [file])!)
            throw new ApiError(409, "The previous load context is still unloading.");
        if (Loaded().Any(p => p.File == file)) throw new ApiError(409, "Plugin is already loaded.");
#if CLIENT
        // PluginAssemblyInfo caches its hash. Re-read the current files before loading a rebuilt DLL.
        var current = new PluginInfoFile(package, file.Path);
        if (!current.AssemblyInfos.Where(i => i.ShoudLoad()).Select(i => i.AssemblyPath.FullPath)
            .SequenceEqual(file.AssemblyInfos.Where(i => i.ShoudLoad()).Select(i => i.AssemblyPath.FullPath)))
            throw new ApiError(409, "Apply the changed plugin manifest in the game's Mods menu.");
        if (current.VerificationResult != AssemblyVerificationResult.Success &&
            ContentPackageManager.GetApprovalStatus(current).Values.Any(s => s != PluginApprovalStatus.Approved))
            throw new ApiError(409, "Confirm the updated plugin in the game's Mods menu before loading it.");
#endif
        try
        {
            file.LoadFile();
            var assembly = Loaded().FirstOrDefault(p => p.File == file).Assembly;
            if (assembly == null) throw new InvalidOperationException("Assembly did not load.");
            file.FinalizeLoad();
            if (logs.LoaderException(since, assembly.GetName().Name)) throw new InvalidOperationException("OnContentLoaded failed.");
        }
        catch (Exception ex)
        {
            if (Loaded().Any(p => p.File == file)) file.UnloadFile();
            throw new ApiError(502, ex.Message + " " + JsonSerializer.Serialize(WireJson.Value(logs.Slice(since, "diagnostics"))));
        }
        return new { mod = package.Name, loaded = true, diagnostics = logs.Slice(since, "diagnostics") };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Unload(PluginInfoFile file)
    {
        var asm = Loaded().FirstOrDefault(p => p.File == file).Assembly ?? throw new ApiError(409, "Target plugin is not loaded.");
        if (asm == typeof(Plugin).Assembly || !asm.IsCollectible) throw new ApiError(403, "Plugin is not unloadable.");
        var weak = new WeakReference(AssemblyLoadContext.GetLoadContext(asm), trackResurrection: true);
        file.UnloadFile();
        return weak;
    }
}
