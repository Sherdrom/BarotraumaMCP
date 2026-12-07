using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace BarotraumaMCP;

internal sealed class Telemetry
{
    // Launch ignores Use's return value; only a successful Use actually fired this projectile.
    internal static readonly MethodInfo Fire = AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.Use),
        [typeof(Character), typeof(float)]);
    private static readonly MethodInfo CharacterAttack = AccessTools.DeclaredMethod(typeof(Character), nameof(Character.ApplyAttack),
        [typeof(Character), typeof(Vector2), typeof(Attack), typeof(float), typeof(Vector2), typeof(bool), typeof(Limb), typeof(float)]);
    private static readonly MethodInfo WallAttack = AccessTools.DeclaredMethod(typeof(Structure), nameof(Structure.AddDamage),
        [typeof(Character), typeof(Vector2), typeof(Attack), typeof(Vector2), typeof(float), typeof(bool)]);

    private long updateStart;
    internal long UpdateStart => updateStart;
    private double lastUpdate, maxUpdate;
    private GameSession? session;
    private Harmony? hooks;
    private long shots, hits, frameCount;
    private double vitality, structure, frameSeconds, minFps, windowMax;
    private int[] baseline = GcCounts(), collections = [0, 0, 0];
    private readonly Queue<object> events = new();
    internal event Action<long, double>? UpdateSample;
#if CLIENT
    internal event Action<double>? DrawSample;
#endif

    private static int[] GcCounts() => [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
    internal void BeginUpdate() => updateStart = Stopwatch.GetTimestamp();
    internal void EndUpdate()
    {
        if (updateStart == 0) return;
        lastUpdate = Stopwatch.GetElapsedTime(updateStart).TotalMilliseconds;
        maxUpdate = Math.Max(maxUpdate, lastUpdate);
        UpdateSample?.Invoke(updateStart, lastUpdate);
        updateStart = 0;
    }

    private void CombatUpdate(long _, double ms) => windowMax = Math.Max(windowMax, ms);
#if CLIENT
    internal void Draw()
    {
        if (DrawSample is { } sample && GameMain.PerformanceCounter?.CurrentFramesPerSecond is double fps && fps > 0) sample(fps);
    }

    private void CombatDraw(double fps)
    {
        frameSeconds += 1 / fps;
        minFps = frameCount++ == 0 ? fps : Math.Min(fps, minFps);
    }

#endif
    internal object Perf() => new
    {
#if CLIENT
        network = Multiplayer.Connected ? new { ping = GameMain.Client.Ping.TryUnwrap(out int ping) ? (int?)ping : null,
            clientCount = Multiplayer.Count, lastSentEntityEventId = GameMain.Client.LastSentEntityEventID } : null,
        particles = GameMain.ParticleManager?.ParticleCount ?? 0,
        fps = GameMain.PerformanceCounter?.CurrentFramesPerSecond ?? 0, smoothedFps = GameMain.PerformanceCounter?.AverageFramesPerSecond ?? 0,
#else
        network = GameMain.Server is { } server ? new { clientCount = Multiplayer.Count, bufferedEntityEvents = server.EntityEventManager.Events.Count } : null,
#endif
        lastUpdateMs = lastUpdate, maxUpdateMs = maxUpdate, items = Item.ItemList.Count, characters = Character.CharacterList.Count,
        hulls = Hull.HullList.Count,
        managedBytes = GC.GetTotalMemory(false), gcCollections = GcCounts()
    };

    internal object Command(JsonElement a, Harmony harmony)
    {
        string action = a.Text("action");
        if (action == "start")
        {
            Simulation.RequireRoundScreen();
            if (hooks == null)
            {
                Reset();
                hooks = harmony;
                UpdateSample += CombatUpdate;
#if CLIENT
                DrawSample += CombatDraw;
#endif
                session = GameMain.GameSession;
                try
                {
                    harmony.Patch(Fire, postfix: Patch(nameof(Shot)));
                    harmony.Patch(CharacterAttack, prefix: Patch(nameof(BeforeCharacter)), postfix: Patch(nameof(AfterCharacter)));
                    harmony.Patch(WallAttack, prefix: Patch(nameof(BeforeWall)), postfix: Patch(nameof(AfterWall)));
                }
                catch { Stop(); throw; }
            }
        }
        else if (action is not ("read" or "stop")) throw new ArgumentException("Unknown metrics action.");
        if (action == "stop") Stop();
        if (a.Flag("reset")) Reset();
        return new { active = hooks != null, shotsFired = shots, hits, totalVitalityDamage = vitality, totalStructureDamage = structure,
            hitEvents = events.ToArray(), fpsSamples = frameCount, averageFps = frameCount == 0 ? 0 : frameCount / frameSeconds,
            minimumFps = minFps, maxUpdateMs = windowMax, gcDelta = hooks == null ? collections : Delta() };
    }

    private static HarmonyMethod Patch(string name) => new(typeof(Telemetry), name);
    private int[] Delta() => [GC.CollectionCount(0) - baseline[0], GC.CollectionCount(1) - baseline[1], GC.CollectionCount(2) - baseline[2]];
    private void Reset()
    {
        shots = hits = frameCount = 0;
        vitality = structure = frameSeconds = minFps = windowMax = 0;
        events.Clear();
        baseline = GcCounts();
        collections = [0, 0, 0];
    }

    internal void Check() { if (hooks != null && (session != GameMain.GameSession || !Simulation.InRoundScreen)) Stop(); }
    internal void Stop()
    {
        if (hooks == null) return;
        UpdateSample -= CombatUpdate;
#if CLIENT
        DrawSample -= CombatDraw;
#endif
        collections = Delta();
        hooks.Unpatch(Fire, AccessTools.Method(typeof(Telemetry), nameof(Shot)));
        hooks.Unpatch(CharacterAttack, HarmonyPatchType.All, hooks.Id);
        hooks.Unpatch(WallAttack, HarmonyPatchType.All, hooks.Id);
        hooks = null;
        session = null;
    }

    private static void Shot(bool __result) { if (__result) Plugin.Active!.Stats.shots++; }
    private sealed record Health(float Vitality, Dictionary<Identifier, float> Strength);
    private static Dictionary<Identifier, float> Strengths(Character c)
    {
        var values = new Dictionary<Identifier, float>();
        foreach (var affliction in c.CharacterHealth.GetAllAfflictions())
        {
            var id = affliction.Prefab.Identifier;
            values[id] = values.GetValueOrDefault(id) + affliction.Strength;
        }
        return values;
    }
    private static void BeforeCharacter(Character __instance, out Health? __state) =>
        __state = __instance.Removed ? null : new(__instance.Vitality, Strengths(__instance));
    private static void AfterCharacter(Character __instance, Attack attack, Character attacker, AttackResult __result, Health? __state)
    {
        if (__state == null || __result.HitLimb == null || __instance.Removed) return;
        double damage = Math.Max(0, __state.Vitality - __instance.Vitality);
        var now = Strengths(__instance);
        var changes = now.Keys.Union(__state.Strength.Keys)
            .Select(id => new { identifier = id.Value, delta = now.GetValueOrDefault(id) - __state.Strength.GetValueOrDefault(id) })
            .Where(x => x.delta != 0).OrderByDescending(x => Math.Abs(x.delta)).Take(12).ToArray();
        var stats = Plugin.Active!.Stats;
        stats.vitality += damage;
        stats.Hit(attacker, attack, __instance, __instance.Name, damage, __instance.HealthPercentage, changes);
    }

    private static float WallDamage(Structure wall)
    {
        float sum = 0;
        for (int i = 0; i < wall.SectionCount; i++) sum += wall.SectionDamage(i);
        return sum;
    }
    private static void BeforeWall(Structure __instance, out float __state) => __state = WallDamage(__instance);
    private static void AfterWall(Structure __instance, Character attacker, Attack attack, AttackResult __result, float __state)
    {
        if (__result.Damage <= 0) return;
        float total = WallDamage(__instance), damage = Math.Max(0, total - __state);
        float capacity = __instance.SectionCount * __instance.MaxHealth;
        var stats = Plugin.Active!.Stats;
        stats.structure += damage;
        stats.Hit(attacker, attack, __instance, __instance.Name, damage, capacity > 0 ? 100 * (1 - total / capacity) : 0, Array.Empty<object>());
    }
    private void Hit(Character? attacker, Attack attack, Entity target, string name, double damage, float health, object afflictions)
    {
        var source = attack.SourceItem;
        var weapon = source?.GetComponent<Projectile>()?.Launcher ?? source;
        hits++;
        if (events.Count == 50) events.Dequeue();
        events.Enqueue(new { attackerId = attacker?.ID, attacker = attacker?.SpeciesName.Value, weapon = weapon?.Prefab.Identifier.Value,
            targetId = target.ID, targetName = name, targetType = target is Character ? "Character" : "Structure", damage, healthPercent = health, afflictions });
    }
}
