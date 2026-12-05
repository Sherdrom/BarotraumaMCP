using System.Runtime.CompilerServices;
using System.Text.Json;
using Barotrauma;
using HarmonyLib;

namespace Smoke;

internal static class ProfileChecks
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Recurse(int depth, Action? inside = null)
    {
        inside?.Invoke();
        if (depth == -2) throw new ArithmeticException("profile fixture");
        return depth <= 0 ? 1 : 1 + Recurse(depth - 1);
    }

    private static bool Skip(int depth, ref int __result)
    {
        if (depth != -1) return true;
        __result = 17;
        return false;
    }

    private static void CheckPrefix(int depth)
    {
        if (depth == -3) throw new ArithmeticException("prefix fixture");
    }

    private static void LateFinalizer(int depth)
    {
        if (depth == -4) throw new ArithmeticException("finalizer fixture");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Other() { }
    private static void NoOp() { }

    internal static void Run(HostClient rpc, Action<Task> pump, Action draw)
    {
        var slots = Exercise(rpc, pump, draw);
        for (int i = 0; slots.IsAlive && i < 10; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Program.Check(!slots.IsAlive, "stopped sampler releases its collectible timer bindings");
        // Leave the profiler active for Program's native Dispose and collectible ALC checks.
        pump(rpc.Value("profile_runtime", new { action = "start" }));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Exercise(HostClient rpc, Action<Task> pump, Action draw)
    {
        JsonElement Call(object args)
        {
            var task = rpc.Value("profile_runtime", args);
            pump(task);
            return task.GetAwaiter().GetResult();
        }
        JsonElement Read() => Call(new { action = "read" });
        static JsonElement Row(JsonElement snapshot) => snapshot.GetProperty("patchedMethods").EnumerateArray()
            .Single(r => r.GetProperty("method").GetString()!.Contains(nameof(Recurse), StringComparison.Ordinal));
        var fixture = new Harmony("Smoke.Profile.Fixture");
        var reordered = new Harmony(fixture.Id + ".DuringSampling");
        var method = AccessTools.DeclaredMethod(typeof(ProfileChecks), nameof(Recurse));
        var phase = AccessTools.DeclaredMethod(typeof(Character), "UpdateAll");
        var other = AccessTools.DeclaredMethod(typeof(ProfileChecks), nameof(Other));
        try
        {
            fixture.Patch(method, prefix: new HarmonyMethod(typeof(ProfileChecks), nameof(CheckPrefix)) { priority = Priority.First + 1 });
            fixture.Patch(other, prefix: new HarmonyMethod(typeof(ProfileChecks), nameof(NoOp)));
            fixture.Patch(phase, prefix: new HarmonyMethod(typeof(ProfileChecks), nameof(NoOp)));
            var idle = Read();
            Program.Check(!idle.GetProperty("active").GetBoolean() && idle.GetProperty("allocatedBytesDelta").GetInt64() == 0 &&
                idle.GetProperty("updates").GetInt64() == 0, "idle runtime profile has an empty window");
            var capped = Call(new { action = "start", owner = "PROFILE.FIX", max_methods = 1 });
            Program.Check(capped.GetProperty("totalMatchedMethods").GetInt32() == 2 && capped.GetProperty("methodsTruncated").GetBoolean() &&
                capped.GetProperty("instrumentedMethods").GetInt32() == 1 && capped.GetProperty("phases").GetArrayLength() >= 6,
                "owner substring, cap and phase overlap applied before patching");
            foreach (object change in new object[] { new { action = "start", owner = "other" }, new { action = "start", max_methods = 2 },
                new { action = "start", include_phases = false } }) pump(rpc.Fails("profile_runtime", change, "409"));
            Call(new { action = "stop" });
            var started = Call(new { action = "start", owner = "profile.fixture", include_phases = false });
            Program.Check(started.GetProperty("totalMatchedMethods").GetInt32() == 3 && !started.GetProperty("methodsTruncated").GetBoolean() &&
                started.GetProperty("phases").GetArrayLength() == 0 && Row(started).GetProperty("owners")[0].ValueEquals(fixture.Id),
                "disabling phases makes externally patched phase methods eligible");
            var timer = Harmony.GetPatchInfo(method).Finalizers.Single();
            string profilerOwner = timer.owner;
            var slots = new WeakReference(timer.PatchMethod.Module.Assembly);
            reordered.Patch(method, prefix: new HarmonyMethod(typeof(ProfileChecks), nameof(Skip)) { before = [profilerOwner] },
                finalizer: new HarmonyMethod(typeof(ProfileChecks), nameof(LateFinalizer)) { after = [profilerOwner] });
            Program.Check(Recurse(2) == 3 && Recurse(-1) == 17, "recursive and skipped originals preserve results");
            foreach (var (depth, message) in new[] { (-2, "profile fixture"), (-3, "prefix fixture"), (-4, "finalizer fixture") })
            {
                try { Recurse(depth); throw new InvalidOperationException("fixture exception lost"); }
                catch (ArithmeticException ex) when (ex.Message == message) { }
            }
            Recurse(0);
            Other();
            Program.Check(Read().GetProperty("patchedMethods").EnumerateArray().Single(m => m.GetProperty("method").GetString()!.Contains("::Other("))
                .GetProperty("calls").GetInt64() == 1, "each patched method has an independent timing bucket");
            var same = Call(new { action = "start", owner = "PROFILE.FIXTURE", limit = 1 });
            var r = Row(same);
            Program.Check(same.GetProperty("patchedMethods").GetArrayLength() == 1 && r.GetProperty("calls").GetInt64() == 8 &&
                r.GetProperty("totalMs").GetDouble() >= r.GetProperty("maxMs").GetDouble() && r.GetProperty("p95Ms").GetDouble() == r.GetProperty("maxMs").GetDouble() &&
                r.GetProperty("avgMs").GetDouble() == r.GetProperty("totalMs").GetDouble() / 8, "one timing per invocation, including skipped, throwing body, prefix and later finalizer");

            Recurse(0, () =>
            {
                var reset = Call(new { action = "read", reset = true });
                Program.Check(reset.GetProperty("active").GetBoolean() && reset.GetProperty("updates").GetInt64() == 0 &&
                    reset.GetProperty("allocatedBytesDelta").GetInt64() == 0 && reset.GetProperty("gcDelta").EnumerateArray().All(v => v.GetInt32() == 0) &&
                    Row(reset).GetProperty("maxMs").GetDouble() == 0, "reset clears all window baselines");
            });
            Program.Check(Row(Read()).GetProperty("calls").GetInt64() == 0, "an in-flight call spanning reset stays outside the new window");
            Recurse(0, () => Thread.Sleep(12));
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 256; i++) Recurse(0);
            long overhead = GC.GetAllocatedBytesForCurrentThread() - before;
            Program.Check(overhead == 0, $"256 instrumented calls allocate {overhead} managed bytes");
            Parallel.For(0, 64, _ => Recurse(2));
            var payload = new byte[1024 * 1024];
            GC.Collect(0);
            GameMain.PerformanceCounter.Update(0.04);
            draw();
            GameMain.PerformanceCounter.Update(0.02);
            draw();
            var window = Read();
            GC.KeepAlive(payload);
            r = Row(window);
            Program.Check(r.GetProperty("calls").GetInt64() == 449 && r.GetProperty("p95Ms").GetDouble() > 0 &&
                r.GetProperty("maxMs").GetDouble() >= 10 && r.GetProperty("p95Ms").GetDouble() < r.GetProperty("maxMs").GetDouble(),
                "parallel recursion counted exactly and P95 uses recent calls while maximum spans the window");
            Program.Check(window.GetProperty("allocatedBytesDelta").GetInt64() >= payload.Length && window.GetProperty("allocatedBytesPerSec").GetDouble() > 0 &&
                window.GetProperty("gcDelta")[0].GetInt32() > 0 && window.GetProperty("averageFps").GetDouble() is > 25 and < 50 &&
                window.GetProperty("minimumFps").GetDouble() == 25 && window.GetProperty("updates").GetInt64() > 0, "window captures managed allocations, GC, updates and rendered FPS");
            Call(new { action = "read", reset = true });
            var samples = new double[136];
            double total = 0;
            for (int i = 0; i < samples.Length; i++)
            {
                Recurse(0, i < 8 ? () => Thread.Sleep(4) : null);
                r = Row(Read());
                double next = r.GetProperty("totalMs").GetDouble();
                samples[i] = next - total;
                total = next;
            }
            Program.Check(Math.Abs(r.GetProperty("p95Ms").GetDouble() - samples[^128..].Order().ElementAt(121)) < 0.000001,
                "P95 equals the measured nearest rank of the latest 128 samples after ring wrap");
            var stopped = Call(new { action = "stop" });
            Program.Check(Recurse(-1) == 17 && Harmony.GetPatchInfo(method).Prefixes.Count == 2 &&
                !Harmony.GetAllPatchedMethods().Any(m => Harmony.GetPatchInfo(m).Owners.Contains(profilerOwner)) &&
                stopped.GetRawText() == Read().GetRawText(), "stop removes only profiler patches and freezes the entire window");
            var defaults = Call(new { action = "start" });
            Program.Check(defaults.GetProperty("ownerFilter").ValueKind == JsonValueKind.Null && defaults.GetProperty("maxMethods").GetInt32() == 32 &&
                defaults.GetProperty("includePhases").GetBoolean() && Row(defaults).GetProperty("owners")[0].ValueEquals(fixture.Id) &&
                defaults.GetProperty("patchedMethods").EnumerateArray().All(m => m.GetProperty("owners").EnumerateArray().Any(o =>
                    !o.GetString()!.StartsWith("BarotraumaMCPClient,", StringComparison.Ordinal))), "default profile includes foreign owners and excludes MCP-only methods");
            Call(new { action = "stop" });
            return slots;
        }
        finally { reordered.UnpatchSelf(); fixture.UnpatchSelf(); }
    }
}
