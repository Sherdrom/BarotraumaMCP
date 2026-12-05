using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Barotrauma;
using Barotrauma.Networking;
using FarseerPhysics.Dynamics;
using HarmonyLib;

namespace BarotraumaMCP;

internal sealed class RuntimeProfiler(Telemetry stats, string pluginOwner)
{
    private sealed class Timing(string name, string[]? owners)
    {
        internal readonly string Name = name;
        internal readonly string[]? Owners = owners;
        private readonly double[] recent = new double[128];
        internal long Calls;
        internal double TotalMs, MaxMs;
        internal double AvgMs => Calls == 0 ? 0 : TotalMs / Calls;
        internal double P95Ms()
        {
            if (Calls == 0) return 0;
            var last = recent[..(int)Math.Min(Calls, recent.Length)];
            Array.Sort(last);
            return last[(int)Math.Ceiling(0.95 * last.Length) - 1];
        }
        internal void Add(double ms)
        {
            recent[Calls++ % recent.Length] = ms;
            TotalMs += ms;
            MaxMs = Math.Max(MaxMs, ms);
        }
        internal void Reset() { Calls = 0; TotalMs = MaxMs = 0; }
    }

    // Commands and frame callbacks run on the game thread. Patched methods can finish on any thread.
    [ThreadStatic] private static bool inTimer;
    private bool collecting;
    private FieldInfo? sink;
    private readonly object gate = new();
    private Timing[] rows = [];
    private Harmony? harmony;
    private GameSession? session;
    private string? ownerFilter;
    private bool includePhases = true;
    private int maxMethods = 32, matched, instrumented;
    private int updateThread;
    private long since, updates, baselineBytes, allocatedBytes;
    private double elapsedMs, totalUpdateMs, maxUpdateMs;
    private readonly int[] baselineGc = new int[3], gcDelta = new int[3];
#if CLIENT
    private long draws;
    private double drawSeconds, minimumFps;
    private void Draw(double fps)
    {
        drawSeconds += 1 / fps;
        minimumFps = draws++ == 0 ? fps : Math.Min(minimumFps, fps);
    }
#endif

    internal object Command(JsonElement a)
    {
        bool reset = a.Flag("reset");
        switch (a.Text("action"))
        {
            case "start":
                Simulation.RequireRoundScreen();
                if (harmony == null)
                {
                    ownerFilter = a.TryGetProperty("owner", out var filter) ? filter.GetString() : null;
                    includePhases = a.Flag("include_phases", true);
                    maxMethods = a.Int("max_methods", 32, 1, 64);
                    Start();
                    reset = true;
                }
                else if ((a.TryGetProperty("owner", out var owner) && !string.Equals(owner.GetString(), ownerFilter, StringComparison.OrdinalIgnoreCase)) ||
                    a.Flag("include_phases", includePhases) != includePhases || a.Int("max_methods", maxMethods, 1, 64) != maxMethods)
                    throw new ApiError(409, "Stop the active profiler before changing sampling options.");
                break;
            case "stop": Stop(); break;
            case "read": break;
            default: throw new ArgumentException("Unknown profile action.");
        }

        lock (gate)
        {
            if (reset)
            {
                Reset();
                collecting = harmony != null;
            }
            else if (harmony != null) Capture();
            int limit = a.Int("limit", 20, 1, 50);
            var ranked = rows.OrderByDescending(r => r.TotalMs).ThenBy(r => r.Name, StringComparer.Ordinal);
            return new { active = harmony != null, elapsedMs, ownerFilter, includePhases, maxMethods, updates, totalUpdateMs, maxUpdateMs,
                allocatedBytesDelta = allocatedBytes, allocatedBytesPerSec = elapsedMs > 0 ? allocatedBytes * 1000d / elapsedMs : 0,
                gcDelta = gcDelta.ToArray(),
#if CLIENT
                averageFps = draws == 0 ? 0 : draws / drawSeconds, minimumFps,
#endif
                instrumentedMethods = instrumented, totalMatchedMethods = matched, methodsTruncated = matched > instrumented,
                phases = ranked.Where(r => r.Owners == null).Take(limit).Select(r => new { name = r.Name, calls = r.Calls, totalMs = r.TotalMs,
                    avgMs = r.AvgMs, maxMs = r.MaxMs, p95Ms = r.P95Ms(), sharePercent = totalUpdateMs > 0 ? r.TotalMs * 100 / totalUpdateMs : 0 }).ToArray(),
                patchedMethods = ranked.Where(r => r.Owners != null).Take(limit).Select(r => new { method = r.Name, owners = r.Owners,
                    calls = r.Calls, totalMs = r.TotalMs, avgMs = r.AvgMs, maxMs = r.MaxMs, p95Ms = r.P95Ms() }).ToArray() };
        }
    }

    private void Start()
    {
        harmony = new Harmony(pluginOwner + ".profile_runtime." + Guid.NewGuid().ToString("N"));
        rows = [];
        matched = instrumented = 0;
        try
        {
            var targets = new Dictionary<MethodBase, Timing>();
            void Phase(Type type, string name, params Type[] args)
            {
                var method = AccessTools.DeclaredMethod(type, name, args) ?? throw new MissingMethodException(type.FullName, name);
                targets.Add(method, new Timing(type.Name + "." + name, null));
            }
            if (includePhases)
            {
                Phase(typeof(Character), "UpdateAll", typeof(float), typeof(Camera));
                Phase(typeof(MapEntity), "UpdateAll", typeof(float), typeof(Camera));
                Phase(typeof(Level), "Update", typeof(float), typeof(Camera));
                Phase(typeof(Submarine), "Update", typeof(float));
                Phase(typeof(World), "Step", typeof(float));
                Phase(typeof(CoroutineManager), "Update", typeof(bool), typeof(float));
#if CLIENT
                Phase(typeof(GameClient), "Update", typeof(float));
#else
                Phase(typeof(GameServer), "Update", typeof(float));
#endif
            }
            var matches = Harmony.GetAllPatchedMethods().Where(m => !targets.ContainsKey(m))
                .Select(m => (method: m, name: m.FullDescription(), owners: Harmony.GetPatchInfo(m).Owners.Order(StringComparer.Ordinal).ToArray()))
                .Where(m => m.owners.Any(o => o != pluginOwner && o != harmony.Id &&
                    (ownerFilter == null || o.Contains(ownerFilter, StringComparison.OrdinalIgnoreCase))))
                .OrderBy(m => m.name, StringComparer.Ordinal).ToArray();
            matched = matches.Length;
            foreach (var m in matches.Take(maxMethods))
            {
                targets.Add(m.method, new Timing(m.name, m.owners));
                instrumented++;
            }
            if (targets.Count > 0) InstallTimers(targets);
            session = GameMain.GameSession;
            updateThread = Environment.CurrentManagedThreadId;
            stats.UpdateSample += Update;
#if CLIENT
            stats.DrawSample += Draw;
#endif
        }
        catch { Stop(); throw; }
    }

    // __originalMethod invokes GetMethodFromHandle on every call. Embed a bucket index once in each finalizer.
    private void InstallTimers(Dictionary<MethodBase, Timing> targets)
    {
        var name = new AssemblyName("BarotraumaMCP.RuntimeProfiler." + Guid.NewGuid().ToString("N"));
        var module = AssemblyBuilder.DefineDynamicAssembly(name, AssemblyBuilderAccess.RunAndCollect).DefineDynamicModule("Timers");
        var type = module.DefineType(name.Name + ".Timers", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        var callbackType = typeof(Func<int, long, long>);
        var callback = type.DefineField("Sample", callbackType, FieldAttributes.Public | FieldAttributes.Static);
        void EmitTimer(string method, int index)
        {
            var builder = type.DefineMethod(method, MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(long).MakeByRefType()]);
            builder.DefineParameter(1, ParameterAttributes.None, "__state");
            // if (Sample is { } sample) state = sample(index, state);
            var il = builder.GetILGenerator();
            var sample = il.DeclareLocal(callbackType);
            var done = il.DefineLabel();
            il.Emit(OpCodes.Ldsfld, callback);
            il.Emit(OpCodes.Stloc, sample);
            il.Emit(OpCodes.Ldloc, sample);
            il.Emit(OpCodes.Brfalse_S, done);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, sample);
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldind_I8);
            il.Emit(OpCodes.Callvirt, callbackType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Stind_I8);
            il.MarkLabel(done);
            il.Emit(OpCodes.Ret);
        }
        EmitTimer("Begin", -1);
        for (int i = 0; i < targets.Count; i++) EmitTimer("Finish" + i, i);
        var timers = type.CreateType()!;
        var buckets = rows = targets.Values.ToArray();
        sink = timers.GetField(callback.Name)!;
        sink.SetValue(null, (Func<int, long, long>)((index, start) => Sample(buckets, index, start)));
        var begin = timers.GetMethod("Begin");
        int slot = 0;
        foreach (var original in targets.Keys)
        {
            var owners = Harmony.GetPatchInfo(original)?.Owners.ToArray() ?? [];
            harmony!.Patch(original, prefix: new HarmonyMethod(begin) { priority = Priority.First, before = owners },
                finalizer: new HarmonyMethod(timers.GetMethod("Finish" + slot++)) { priority = Priority.Last, after = owners });
        }
    }

    private long Sample(Timing[] buckets, int index, long start)
    {
        // A mod may patch a clock or lock used by the sampler itself. Only guard the bookkeeping.
        if (inTimer || (index >= 0 && start == 0)) return 0;
        inTimer = true;
        try
        {
            long now = Stopwatch.GetTimestamp();
            if (index < 0) return now;
            lock (gate)
            {
                if (!collecting || buckets != rows || start < since) return 0;
                var row = buckets[index];
                if (row.Owners == null && (Environment.CurrentManagedThreadId != updateThread || stats.UpdateStart < since)) return 0;
                row.Add((now - start) * (1000d / Stopwatch.Frequency));
            }
            return 0; // Consume the invocation-local timestamp even if HarmonyX runs finalizers again.
        }
        finally { inTimer = false; }
    }

    private void Update(long start, double ms)
    {
        if (session != GameMain.GameSession || !Simulation.InRoundScreen) { Stop(); return; }
        if (start < since) return;
        updates++;
        totalUpdateMs += ms;
        maxUpdateMs = Math.Max(maxUpdateMs, ms);
    }

    private void Reset()
    {
        foreach (var row in rows) row.Reset();
        updates = allocatedBytes = 0;
        elapsedMs = totalUpdateMs = maxUpdateMs = 0;
#if CLIENT
        draws = 0;
        drawSeconds = minimumFps = 0;
#endif
        Array.Clear(gcDelta);
        for (int i = 0; i < baselineGc.Length; i++) baselineGc[i] = GC.CollectionCount(i);
        baselineBytes = GC.GetTotalAllocatedBytes(false);
        since = Stopwatch.GetTimestamp();
    }

    private void Capture()
    {
        elapsedMs = Stopwatch.GetElapsedTime(since).TotalMilliseconds;
        allocatedBytes = GC.GetTotalAllocatedBytes(false) - baselineBytes;
        for (int i = 0; i < gcDelta.Length; i++) gcDelta[i] = GC.CollectionCount(i) - baselineGc[i];
    }

    internal void Stop()
    {
        if (harmony == null) return;
        lock (gate)
        {
            if (collecting) Capture();
            collecting = false;
        }
        stats.UpdateSample -= Update;
#if CLIENT
        stats.DrawSample -= Draw;
#endif
        sink?.SetValue(null, null);
        sink = null;
        harmony.UnpatchSelf();
        session = null;
        harmony = null;
    }
}
