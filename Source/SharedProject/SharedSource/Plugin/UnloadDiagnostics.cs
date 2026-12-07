using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Barotrauma;
using HarmonyLib;

namespace BarotraumaMCP;

// Only Context and its value-only findings leave Scan's stack frame.
internal sealed class UnloadDiagnostics(AssemblyLoadContext target, UnloadDiagnostics.Context report, UnloadDiagnostics.Budget budget)
{
    internal sealed record Finding(string category, string path, string target, string detail);
    internal sealed record Context(string name, string state, bool alive, bool trackedByLoader, string[] assemblies)
    {
        public Finding[] findings { get; internal set; } = [];
        public bool truncated { get; internal set; }
        public long scanMs { get; internal set; }
        public string? hint { get; internal set; }
    }

    internal sealed class Budget
    {
        internal readonly Stopwatch Clock = Stopwatch.StartNew();
        internal int Nodes = 32_768;
    }

    private const BindingFlags Fields = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly;
    private static readonly Assembly Game = typeof(GameMain).Assembly;
    private static readonly FieldInfo? InvocationList = typeof(MulticastDelegate).GetField("_invocationList", Fields | BindingFlags.Instance);
    private static readonly FieldInfo? InvocationCount = typeof(MulticastDelegate).GetField("_invocationCount", Fields | BindingFlags.Instance);
    private readonly List<Finding> hits = [];
    private readonly HashSet<object> seen = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<(object Value, string Path, int Depth)> queue = new();
    private string category = "";
    private int remaining, hitLimit, depthLimit;

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Scan(AssemblyLoadContext target, Context report, Budget budget)
    {
        long start = budget.Clock.ElapsedMilliseconds;
        var scan = new UnloadDiagnostics(target, report, budget);
        scan.Run("harmony", scan.HarmonyPatches);
        scan.Run("native", scan.Native);
        scan.Run("console", scan.Commands);
        scan.Run("dotnet", scan.RuntimeRoots);
        scan.Run("json", scan.JsonCache);
        scan.Run("core", scan.Core);
        report.findings = scan.hits.ToArray();
        report.scanMs = budget.Clock.ElapsedMilliseconds - start;
        if (report.state == "unloading" && report.findings.Length == 0)
            report.hint = "No retention path found in the inspected host, Harmony, event, Timer or JSON roots. Check thread stacks, GCHandles, ConditionalWeakTables or CLR internal roots.";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Run(string name, Action roots)
    {
        category = name;
        remaining = 6_144;
        hitLimit = hits.Count + 16;
        depthLimit = name == "native" ? 7 : 4;
        try
        {
            if (!Step()) return;
            roots();
            while (queue.TryDequeue(out var node) && Step())
            {
                try { Inspect(node.Value, node.Path, node.Depth); }
                catch (Exception) { report.truncated = true; }
            }
        }
        catch (Exception) { report.truncated = true; }
        finally { queue.Clear(); seen.Clear(); }
    }

    private bool Step()
    {
        if (--remaining >= 0 && --budget.Nodes >= 0 && budget.Clock.ElapsedMilliseconds < 500 && hits.Count < hitLimit) return true;
        report.truncated = true;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void HarmonyPatches()
    {
        // Harmony's PatchMethod getter resolves a token and stores a strong MethodInfo when this field is empty.
        var patchMethod = typeof(Patch).GetField("patchMethod", Fields | BindingFlags.Instance);
        if (patchMethod == null) { report.truncated = true; return; }
        foreach (var original in Harmony.GetAllPatchedMethods())
        {
            if (!Step()) return;
            var info = Harmony.GetPatchInfo(original);
            if (info == null) continue;
            foreach (var (kind, patches) in new[] { ("prefix", info.Prefixes), ("postfix", info.Postfixes),
                ("transpiler", info.Transpilers), ("finalizer", info.Finalizers) })
                foreach (var patch in patches)
                {
                    if (!Step()) return;
                    if (patchMethod.GetValue(patch) is not MethodInfo method) continue;
                    if (AssemblyLoadContext.GetLoadContext(method.Module.Assembly) == target)
                        hits.Add(new(category, $"{MethodName(original)}({string.Join(", ", original.GetParameters().Select(p => p.ParameterType.Name))}) [{kind}]",
                            MethodName(method), "owner=" + patch.owner));
                }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Native()
    {
        var loader = Game.GetType("Barotrauma.Plugins.PluginLoader", true)!;
        Root(loader, "TransientServices");
        Root(loader, "loadedPlugins");
        var data = Game.GetType("Barotrauma.PluginData", true)!;
        Root(data, "cachedDelegates");
        Root(data, "LoadedPluginData");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Commands()
    {
        if (Read(ConsoleLog.Native, null, "commands") is not IList commands) return;
        var command = ConsoleLog.Native.GetNestedType("Command", BindingFlags.Public | BindingFlags.NonPublic)!;
        var fields = command.GetFields(Fields | BindingFlags.Instance).Where(f => typeof(Delegate).IsAssignableFrom(f.FieldType)).ToArray();
        var names = command.GetField("Names", Fields | BindingFlags.Instance);
        for (int i = 0; i < commands.Count && Step(); i++)
        {
            var row = commands[i];
            string label = names?.GetValue(row) is ImmutableArray<Identifier> ids && !ids.IsDefaultOrEmpty ? $", {ids[0].Value}" : "";
            foreach (var field in fields)
                Add(field.GetValue(row), $"Barotrauma.DebugConsole.Commands[{i}{label}].{field.Name}", 0);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RuntimeRoots()
    {
        // .NET 8 forwards several AppDomain events to AppContext and AssemblyLoadContext.
        foreach (var type in new[] { typeof(AppDomain), typeof(AppContext), typeof(AssemblyLoadContext) })
            foreach (var field in type.GetFields(Fields | BindingFlags.Static | BindingFlags.Instance))
                if (typeof(Delegate).IsAssignableFrom(field.FieldType) && (field.IsStatic || type == typeof(AppDomain)))
                    Add(field.GetValue(field.IsStatic ? null : AppDomain.CurrentDomain), $"{type.FullName}.{field.Name}", 0);

        var queueType = typeof(Timer).Assembly.GetType("System.Threading.TimerQueue");
        if (queueType == null || Read(queueType, null, "<Instances>k__BackingField") is not Array queues) { report.truncated = true; return; }
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < queues.Length; i++)
            foreach (string head in new[] { "_shortTimers", "_longTimers" })
            {
                if (!Step()) return;
                object? timer = Read(queueType, queues.GetValue(i), head);
                for (int j = 0; timer != null && visited.Add(timer); j++)
                {
                    if (!Step()) return;
                    var type = timer.GetType();
                    string path = $"System.Threading.TimerQueue.Instances[{i}].{head}[{j}]";
                    Add(Read(type, timer, "_timerCallback"), path + "._timerCallback", 0);
                    Add(Read(type, timer, "_state"), path + "._state", 0);
                    timer = Read(type, timer, "_next");
                }
            }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void JsonCache()
    {
        const string path = "System.Text.Json.JsonSerializerOptions.Default";
        if (Read(typeof(JsonSerializerOptions), null, "s_defaultOptions") is not JsonSerializerOptions options) return;
        foreach (string field in new[] { "_lastTypeInfo", "_objectTypeInfo" })
            if (Read(typeof(JsonSerializerOptions), options, field) is JsonTypeInfo info)
                Add(info.Type, path + "." + field + ".Type", 0);
        object? context = Read(typeof(JsonSerializerOptions), options, "_cachingContext");
        // Inspect existing entries directly. Asking the serializer for metadata would populate the cache.
        int i = 0;
        if (context != null && Read(context.GetType(), context, "_cache") is IDictionary cache)
            foreach (DictionaryEntry entry in cache)
            {
                if (!Step()) return;
                Add(entry.Key, $"{path}._cachingContext._cache[{i++}].Key", 0);
            }

        // The default resolver also keeps constructor/member accessors after an options cache entry goes away.
        var accessor = Read(typeof(DefaultJsonTypeInfoResolver), null, "s_memberAccessor");
        if (accessor?.GetType().Name != "ReflectionEmitCachingMemberAccessor") return;
        var members = Read(accessor.GetType(), null, "s_cache");
        if (members == null || Read(members.GetType(), members, "_cache") is not IDictionary entries) return;
        i = 0;
        foreach (DictionaryEntry entry in entries)
        {
            if (!Step()) return;
            if (entry.Key is not ValueTuple<string, Type, MemberInfo> key) continue;
            string memberPath = $"{accessor.GetType().FullName}.s_cache._cache[{i++}].Key";
            Add(key.Item2, memberPath + ".Item2", 0);
            Add(key.Item3, memberPath + ".Item3", 0);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Core()
    {
        Type[] types = [typeof(GameMain), typeof(Screen), ConsoleLog.Native, typeof(ContentPackageManager),
            typeof(ContentPackageManager.EnabledPackages), typeof(Entity), typeof(Item), typeof(Character), typeof(Hull),
            typeof(Level), typeof(Submarine), typeof(GameSession), typeof(ItemPrefab), typeof(CharacterPrefab), typeof(CoroutineManager),
            typeof(SerializableProperty), Game.GetType("Barotrauma.NetSerializableProperties", true)!, typeof(ReflectionUtils),
#if CLIENT
            typeof(GUI),
#endif
        ];
        foreach (var type in types)
            foreach (var field in type.GetFields(Fields | BindingFlags.Static))
            {
                if (!Step()) return;
                if (field.IsLiteral || Leaf(field.FieldType) || type == ConsoleLog.Native && field.Name == "commands") continue;
                try { Add(field.GetValue(null), $"{type.FullName}.{field.Name}", 0); }
                catch (Exception) { report.truncated = true; }
            }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Root(Type type, string field) => Add(Read(type, null, field), $"{type.FullName}.{field}", 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object? Read(Type type, object? owner, string name)
    {
        var field = type.GetField(name, Fields | (owner == null ? BindingFlags.Static : BindingFlags.Instance));
        if (field == null) report.truncated = true;
        return field?.GetValue(owner);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Leaf(Type t) => t.IsPrimitive || t == typeof(string) || t.IsEnum && !t.IsCollectible || t.IsPointer || t.IsFunctionPointer;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Add(object? value, string path, int depth)
    {
        if (value == null || Leaf(value.GetType())) return;
        // Record distinct incoming references even when several events or cache keys point to the same method/type.
        if (value is Delegate or AssemblyLoadContext || value.GetType().Assembly == typeof(object).Assembly && value is (MemberInfo or Assembly))
        {
            if (Step()) Inspect(value, path, depth);
        }
        else if (seen.Add(value)) queue.Enqueue((value, path, depth));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string MethodName(MethodBase m) => $"{m.DeclaringType?.FullName}.{m.Name}";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool Owned(Type t)
    {
        if (!t.IsCollectible || !Step()) return false;
        if (AssemblyLoadContext.GetLoadContext(t.Assembly) == target) return true;
        if (t.HasElementType) return Owned(t.GetElementType()!);
        return t.IsConstructedGenericType && t.GenericTypeArguments.Any(Owned);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool OwnedMember(MemberInfo member) =>
        member.ReflectedType != null && Owned(member.ReflectedType) ||
        member.DeclaringType != null && Owned(member.DeclaringType) ||
        member is MethodInfo { IsConstructedGenericMethod: true } method && method.GetGenericArguments().Any(Owned);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Inspect(object value, string path, int depth)
    {
        var type = value.GetType();
        if (value is Delegate callback)
        {
            // GetInvocationList() copies the entire multicast array before a budget check is possible.
            if (InvocationList?.GetValue(callback) is object[] list && InvocationCount?.GetValue(callback) is IntPtr count)
            {
                for (int i = 0; i < Math.Min(list.Length, count.ToInt64()) && Step(); i++)
                    if (list[i] is Delegate handler) Callback(handler, $"{path}[{i}]", depth);
            }
            else
            {
                if (InvocationList == null || InvocationCount == null) report.truncated = true;
                Callback(callback, path, depth);
            }
            return;
        }
        // Custom reflection wrappers can override accessors. Walk their fields like any other plugin instance.
        bool runtime = type.Assembly == typeof(object).Assembly;
        string? match = value switch
        {
            Type t when runtime => Owned(t) ? t.ToString() : null,
            MemberInfo m when runtime => OwnedMember(m) ? $"{m.DeclaringType?.FullName}.{m.Name}" : null,
            Assembly a when runtime => AssemblyLoadContext.GetLoadContext(a) == target ? a.GetName().Name : null,
            AssemblyLoadContext alc => alc == target ? report.name : null,
            _ => Owned(type) ? type.FullName : null
        };
        if (match != null) { hits.Add(new(category, path, match, type.Name)); return; }
        if (runtime && value is (MemberInfo or Assembly) || value is AssemblyLoadContext or WeakReference) return;

        // Enumerate only framework collections. Never call a mod's enumerator, property getter or ToString.
        bool collection = value is Array || type.Assembly == typeof(List<>).Assembly && type.Namespace == "System.Collections.Generic" ||
            type.Assembly == typeof(ImmutableArray).Assembly && type.Namespace == "System.Collections.Immutable" ||
            type.IsGenericType && type.GetGenericTypeDefinition() == typeof(System.Collections.Concurrent.ConcurrentDictionary<,>);
        if (collection && value is IEnumerable items)
        {
            if (depth >= depthLimit) { report.truncated = true; return; }
            int i = 0;
            foreach (var item in items)
            {
                if (++i > (category == "core" ? 32 : 256) || !Step()) { report.truncated = true; break; }
                Add(item, $"{path}[{i - 1}]", depth + 1);
            }
            return;
        }

        bool pair = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>);
        if (!pair && type.Assembly != Game && type.Assembly != typeof(Identifier).Assembly && !type.Assembly.IsCollectible) return;
        for (Type? parent = type; parent != null && parent != typeof(object); parent = parent.BaseType)
            foreach (var field in parent.GetFields(Fields | BindingFlags.Instance))
            {
                if (Leaf(field.FieldType)) continue;
                if (depth >= depthLimit || !Step()) { report.truncated = true; return; }
                Add(field.GetValue(value), path + "." + field.Name, depth + 1);
            }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Callback(Delegate d, string path, int depth)
    {
        if (AssemblyLoadContext.GetLoadContext(d.Method.Module.Assembly) == target || OwnedMember(d.Method) ||
            d.Target != null && Owned(d.Target.GetType()) || Owned(d.GetType()))
            hits.Add(new(category, path, MethodName(d.Method), "delegate"));
        else if (depth < depthLimit) Add(d.Target, path + ".Target", depth + 1);
        else if (d.Target != null) report.truncated = true;
    }
}
