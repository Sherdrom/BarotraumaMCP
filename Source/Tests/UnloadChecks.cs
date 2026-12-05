using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;

namespace Smoke;

internal static class UnloadChecks
{
    private const string Owner = "smoke.unload.leak";

    internal static bool Has(JsonElement context, string category, string path, string target) =>
        context.GetProperty("findings").EnumerateArray().Any(f => f.GetProperty("category").ValueEquals(category) &&
            f.GetProperty("path").GetString()!.Contains(path) && f.GetProperty("target").GetString()!.Contains(target));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Original() => 17;

    private static void OtherSubscriber(object? sender, EventArgs args) { }

    private static Queue<Action> Actions => (Queue<Action>)typeof(GameMain)
        .GetField("postContentLoadActions", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Context, Timer Timer) Retain()
    {
        var asm = AssemblyLoadContext.All.SelectMany(c => c.Assemblies).Single(a => a.GetName().Name == "Dummy");
        var type = asm.GetType("Dummy", true)!;
        var method = type.GetMethod("Retained")!;
        new Harmony(Owner).Patch(typeof(UnloadChecks).GetMethod(nameof(Original), BindingFlags.NonPublic | BindingFlags.Static)!,
            prefix: new HarmonyMethod(method));
        Actions.Enqueue(method.CreateDelegate<Action>());
        AppDomain.CurrentDomain.ProcessExit += OtherSubscriber;
        AppDomain.CurrentDomain.ProcessExit += type.GetMethod("Exiting")!.CreateDelegate<EventHandler>();
        // Exercise both the real options metadata and the default resolver's constructor accessor.
        _ = JsonSerializerOptions.Default.GetTypeInfo(asm.GetType("IDummyMarker", true)!);
        var timer = new Timer(type.GetMethod("Timeout")!.CreateDelegate<TimerCallback>(), null, 300_000, -1);
        return (new WeakReference(AssemblyLoadContext.GetLoadContext(asm), true), timer);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Release(WeakReference weak, Timer timer)
    {
        timer.Dispose();
        new Harmony(Owner).UnpatchSelf();
        var alc = (AssemblyLoadContext)weak.Target!;
        for (int i = Actions.Count; i > 0; i--)
        {
            var action = Actions.Dequeue();
            if (AssemblyLoadContext.GetLoadContext(action.Method.Module.Assembly) != alc) Actions.Enqueue(action);
        }
        var asm = alc.Assemblies.Single(a => a.GetName().Name == "Dummy");
        AppDomain.CurrentDomain.ProcessExit -= asm.GetType("Dummy", true)!.GetMethod("Exiting")!.CreateDelegate<EventHandler>();
        AppDomain.CurrentDomain.ProcessExit -= OtherSubscriber;
        var marker = asm.GetType("IDummyMarker", true)!;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var cache = typeof(JsonSerializerOptions).GetField("_cachingContext", fields)!.GetValue(JsonSerializerOptions.Default)!;
        ((IDictionary)cache.GetType().GetField("_cache", fields)!.GetValue(cache)!).Remove(marker);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReleaseJsonAccessor(WeakReference weak)
    {
        var marker = ((AssemblyLoadContext)weak.Target!).Assemblies.Single(a => a.GetName().Name == "Dummy").GetType("IDummyMarker", true)!;
        var accessor = typeof(JsonSerializerOptions).Assembly.GetType("System.Text.Json.Serialization.Metadata.ReflectionEmitCachingMemberAccessor", true)!;
        var cache = accessor.GetField("s_cache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var entries = (IDictionary)cache.GetType().GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!;
        entries.Remove(("CreateParameterlessConstructor", marker, (MemberInfo?)null));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (GCHandle Handle, WeakReference Weak) Orphan()
    {
        string path = Path.GetFullPath("LocalMods/Dummy/filelist.xml");
        var doc = XDocument.Load(path);
        doc.Root!.SetAttributeValue("name", "Unregistered fixture");
        var file = new RegularPackage(doc, path).Files.OfType<PluginInfoFile>().Single();
        var alc = (PluginLoadContext)Activator.CreateInstance(typeof(PluginLoadContext), BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance, null, [file, "Orphan", true], null)!;
        alc.LoadFromAssemblyPath(typeof(UnloadChecks).Assembly.Location);
        return (GCHandle.Alloc(alc), new WeakReference(alc, true));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReleaseOrphan(GCHandle handle)
    {
        ((PluginLoadContext)handle.Target!).Unload();
        handle.Free();
    }

    private static async Task CheckLeak(HostClient rpc)
    {
        var (weak, timer) = Retain();
        try
        {
            var preflight = await rpc.Value("diagnose_unload", new { mod = "dUmMy", force_gc = false });
            var matches = preflight.GetProperty("contexts");
            var pre = matches.EnumerateArray().Single(c => c.GetProperty("state").ValueEquals("loaded"));
            Program.Check(matches.GetArrayLength() == 2 && !preflight.GetProperty("gcForced").GetBoolean() &&
                Has(pre, "native", "Barotrauma.", "Dummy.Tick"), "loaded preflight distinguishes two ALCs sharing the directory alias");
            var failed = await rpc.Call("reload_mod", new { mod = "Dummy", build = false });
            string error = failed.GetProperty("content")[0].GetProperty("text").GetString()!;
            Program.Check(failed.GetProperty("isError").GetBoolean() && error.Contains("contextCollected") && error.Contains(Owner) &&
                error.Contains("postContentLoadActions") && !error.Contains("Orphan"), "reload diagnoses only its own detached ALC and reports patch owner and static root");
            var listed = (await rpc.Value("list_mods")).GetProperty("unloadingContexts").EnumerateArray().Single(row =>
                row.GetProperty("assemblies").EnumerateArray().Any(a => a.ValueEquals("Dummy")));
            var result = await rpc.Value("diagnose_unload");
            var context = result.GetProperty("contexts").EnumerateArray().Single(c => c.GetProperty("name").ToString() == listed.GetProperty("name").ToString());
            Program.Check(listed.GetProperty("trackedByLoader").GetBoolean() && result.GetProperty("gcForced").GetBoolean() &&
                context.GetProperty("trackedByLoader").GetBoolean() && context.GetProperty("alive").GetBoolean() &&
                context.GetProperty("state").ValueEquals("unloading"), "detached survivor remains visible through the native loader weak reference");
            foreach (var (category, path, target) in new[] { ("harmony", "Original", "Dummy.Retained"), ("core", "postContentLoadActions", "Dummy.Retained"),
                ("dotnet", "_timerCallback", "Dummy.Timeout"), ("dotnet", "ProcessExit[", "Dummy.Exiting"), ("json", "_cache[", "IDummyMarker") })
            {
                if (!Has(context, category, path, target)) throw new Exception("Missing " + category + " in " + context);
                Program.Check(true, "detached ALC has " + category + " retention path to " + target);
            }
        }
        finally { Release(weak, timer); }
        // Drop even the disposed timer, whose callback is still a field until the timer object dies.
        timer = null!;
        try
        {
            var accessor = await rpc.Value("diagnose_unload", new { mod = "Dummy" });
            Program.Check(Has(accessor.GetProperty("contexts").EnumerateArray().Single(c => c.GetProperty("trackedByLoader").GetBoolean()),
                "json", "ReflectionEmitCachingMemberAccessor", "IDummyMarker"),
                "default resolver accessor survives removal of the options cache entry");
        }
        finally { ReleaseJsonAccessor(weak); }
        var cleared = await rpc.Value("diagnose_unload", new { mod = "Dummy" });
        Program.Check(!weak.IsAlive && cleared.GetProperty("contexts").EnumerateArray().Single().GetProperty("name").ValueEquals("Orphan"),
            "removing the patch, static delegate, multicast event, timer and JSON roots collects the diagnosed native ALC");
    }

    internal static async Task Run(HostClient rpc)
    {
        var orphan = Orphan();
        try
        {
            await CheckLeak(rpc);
            foreach (string alias in new[] { "Unregistered fixture", "Dummy", "Smoke" })
            {
                var result = await rpc.Value("diagnose_unload", new { mod = alias });
                var row = result.GetProperty("contexts").EnumerateArray().Single();
                Program.Check(row.GetProperty("name").ValueEquals("Orphan") && row.GetProperty("state").ValueEquals("unloading") &&
                    !row.GetProperty("trackedByLoader").GetBoolean() && row.GetProperty("findings").GetArrayLength() == 0 &&
                    row.GetProperty("hint").GetString()!.Contains("GCHandle"), "untracked ALC with only a GCHandle matched by " + alias);
            }
        }
        finally { ReleaseOrphan(orphan.Handle); }
        await rpc.Value("diagnose_unload");
        Program.Check(!orphan.Weak.IsAlive, "untracked ALC collected after releasing its handle");
        await rpc.Value("plugin_load", new { mod = "Dummy" });
    }
}
