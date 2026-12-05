using System.Diagnostics;
using System.Reflection;
#if CLIENT
using System.Reflection.Emit;
#endif
using System.Text.Json;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using HarmonyLib;

namespace BarotraumaMCP;

internal sealed class NetworkMetrics(ISimpleHookService hooks)
{
    private static NetworkMetrics? Active;
    private readonly Stopwatch clock = new();
    private readonly List<MethodInfo> patched = new();
    private Harmony? harmony;
    private GameSession? session;
    private NetworkMember? member;
    private readonly Dictionary<(string Entity, string Identifier, string Event, uint Package), long> groups = new();
    private long created, sent, received, other;
    private NetworkTraffic? traffic;
    private static readonly Func<ushort, ushort, bool> MoreRecent = AccessTools.Method(
        typeof(NetworkMember).Assembly.GetType("Barotrauma.Networking.NetIdUtils"), "IdMoreRecent").CreateDelegate<Func<ushort, ushort, bool>>();
#if SERVER
    private int peakBuffered;
    private bool hadClients;
    private readonly Dictionary<byte, int> peakUnacked = new();
    private static Type Manager => typeof(ServerEntityEventManager);
    private static readonly Type BufferedEvent = Manager.GetNestedType("BufferedEvent", BindingFlags.NonPublic)!;
    private static readonly AccessTools.FieldRef<object, IClientSerializable> BufferedEntity =
        AccessTools.FieldRefAccess<IClientSerializable>(BufferedEvent, "TargetEntity");
    private static readonly AccessTools.FieldRef<object, uint> BufferedHash =
        AccessTools.FieldRefAccess<uint>(BufferedEvent, "PluginContentPackageHash");
    private static string Role => "server";
#else
    private ushort lastAck;
    private long ackDelta;
    private static Type Manager => typeof(GameClient).Assembly.GetType("Barotrauma.Networking.ClientEntityEventManager", true)!;
    private static string Role => GameMain.Client == null ? "singleplayer" : "client";
#endif

    internal object Command(JsonElement a, Harmony owner)
    {
        string action = a.Text("action");
        bool reset = a.Flag("reset");
        if (action == "start" && harmony == null)
        {
            Simulation.RequireRoundScreen();
            harmony = owner;
            session = GameMain.GameSession;
            member = GameMain.NetworkMember;
            traffic = null;
#if SERVER
            hadClients = false;
#endif
            try
            {
                if (member != null)
                {
                    Hook(Manager, "CreateEvent", nameof(Created), prefix: nameof(BeforeCreate));
                    Hook(typeof(NetEntityEventManager), "Write", nameof(Written));
#if SERVER
                    Hook(Manager, "BufferEvent", nameof(Buffered));
#else
                    Patch(AccessTools.DeclaredMethod(Manager, "Read"), new HarmonyMethod(typeof(NetworkMetrics), nameof(ObserveRead)));
                    Hook(Manager, "ClearSelf", nameof(AckCleared));
                    Hook(typeof(GameClient), "OnClientPeerDisconnect", nameof(Disconnected));
#endif
                    traffic = NetworkTraffic.Open(member, Patch);
                }
                hooks.RegisterHook<PluginOnPostUpdateDelegate>(Tick);
                Active = this;
                Reset();
                reset = false;
            }
            catch { Stop(); throw; }
        }
        if (harmony != null) Update();
        if (action == "stop") Stop();
        if (reset) Reset();
        int limit = a.Int("limit", 20, 1, 50);
        var top = groups.OrderByDescending(p => p.Value).ThenBy(p => p.Key.Entity, StringComparer.Ordinal)
            .ThenBy(p => p.Key.Identifier, StringComparer.Ordinal).ThenBy(p => p.Key.Event, StringComparer.Ordinal).ThenBy(p => p.Key.Package).Take(limit)
            .Select(p => new { entityType = p.Key.Entity, identifier = p.Key.Identifier,
                eventType = p.Key.Package == 0 ? p.Key.Event : $"plugin:{p.Key.Package:x8}/{p.Key.Event}", count = p.Value }).ToArray();
        int clientCount = Multiplayer.Count;
        bool online = Multiplayer.Connected && (Role == "client" || clientCount > 0);
        return new { active = harmony != null, role = Role, elapsedMs = clock.ElapsedMilliseconds, clientCount,
            createdEvents = created, sentEvents = sent, receivedEvents = received, topEvents = top, otherEvents = other,
            truncated = other > 0 || groups.Count > limit,
#if SERVER
            bufferedEvents = GameMain.Server?.EntityEventManager?.Events.Count, peakBufferedEvents = peakBuffered,
            clients = peakUnacked.OrderBy(p => p.Key).Select(p => new { clientId = p.Key, peakUnacknowledgedEvents = p.Value }).ToArray(),
#else
            lastSentEntityEventIdDelta = Multiplayer.Connected ? (long?)ackDelta : null,
            ping = Multiplayer.Connected && GameMain.Client.Ping.TryUnwrap(out int ping) ? (int?)ping : null,
#endif
            transport = online ? traffic?.Snapshot(clock.Elapsed.TotalSeconds) : null };
    }

    private void Hook(Type type, string method, string postfix, string? prefix = null)
    {
        var original = AccessTools.DeclaredMethod(type, method);
        patched.Add(original);
        harmony!.Patch(original, prefix: prefix == null ? null : new HarmonyMethod(typeof(NetworkMetrics), prefix),
            postfix: new HarmonyMethod(typeof(NetworkMetrics), postfix));
    }

    private void Patch(MethodInfo method, HarmonyMethod transpiler)
    {
        patched.Add(method);
        harmony!.Patch(method, transpiler: transpiler);
    }

    private void Reset()
    {
        clock.Reset();
        if (harmony != null) clock.Start();
        groups.Clear();
        created = sent = received = other = 0;
#if SERVER
        peakUnacked.Clear();
        peakBuffered = 0;
#else
        lastAck = GameMain.Client?.LastSentEntityEventID ?? 0;
        ackDelta = 0;
#endif
        traffic?.Reset();
        if (harmony != null) Update();
    }

    private void Tick(float _) { if (Active == this) Update(); }

    private void Update()
    {
        if (session != GameMain.GameSession || member != GameMain.NetworkMember || !Simulation.InRoundScreen)
        {
            Stop();
            return;
        }
#if SERVER
        if (GameMain.Server is not { EntityEventManager: { } manager } server) return;
        var clients = server.ConnectedClients;
        if (hadClients && clients.Count == 0) { Stop(); return; }
        hadClients = clients.Count > 0;
        peakBuffered = Math.Max(peakBuffered, manager.Events.Count);
        foreach (var client in clients)
        {
            if (!client.InGame) continue;
            var queue = client.NeedsMidRoundSync ? manager.UniqueEvents : manager.Events;
            // Queue IDs are consecutive; mid-round sync has its own sequence and advertised end.
            int count = client.NeedsMidRoundSync ? Math.Min((int)client.UnreceivedEntityEventCount, queue.Count) : queue.Count;
            ushort ack = client.LastRecvEntityEventID;
            int unacked = count > 0 && MoreRecent(queue[count - 1].ID, ack)
                ? Math.Min((int)unchecked((ushort)(queue[count - 1].ID - ack)), count) : 0;
            peakUnacked[client.SessionId] = Math.Max(peakUnacked.GetValueOrDefault(client.SessionId), unacked);
        }
#else
        if (member is GameClient client)
        {
            if (!Multiplayer.Connected) { Stop(); return; }
            ushort ack = client.LastSentEntityEventID;
            if (MoreRecent(ack, lastAck))
            {
                ackDelta += unchecked((ushort)(ack - lastAck));
                lastAck = ack;
            }
        }
#endif
    }

    internal void Stop()
    {
        if (harmony == null) return;
        if (Active == this) hooks.DeregisterHook<PluginOnPostUpdateDelegate>(Tick);
        Active = null;
        clock.Stop();
        try { traffic?.Stop(); }
        finally
        {
            foreach (var method in patched) harmony.Unpatch(method, HarmonyPatchType.All, harmony.Id);
            patched.Clear();
            harmony = null;
            session = null;
            member = null;
        }
    }

    // The native sequence increments only after validation and duplicate suppression.
    private static void BeforeCreate(ushort ___ID, out ushort __state) => __state = ___ID;
    private static void Created(ushort ___ID, ushort __state, INetSerializable entity, NetEntityEvent.IData? extraData, Option<uint> pluginContentPackageHash)
    {
        if (___ID == __state || Active is not { } window) return;
        window.created++;
        window.Count(entity, extraData, pluginContentPackageHash.Fallback(0));
#if SERVER
        window.peakBuffered = Math.Max(window.peakBuffered, GameMain.Server.EntityEventManager.Events.Count);
#endif
    }

    private static void Written(List<NetEntityEvent> sentEvents)
    {
        if (Active is not { } window) return;
        window.sent += sentEvents.Count;
        foreach (var e in sentEvents) window.Count((INetSerializable)e.Entity, e.Data, e.PluginContentPackageHash.Fallback(0));
    }

#if SERVER
    private static void Buffered(object bufferedEvent) => Received(BufferedEntity(bufferedEvent), BufferedHash(bufferedEvent));
#else
    // ReadEvent is a one-call wrapper that the running game may already have inlined.
    // Observe both accepted dispatches in Read itself, after the native handler returns.
    private static IEnumerable<CodeInstruction> ObserveRead(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var hash = generator.DeclareLocal(typeof(uint));
        var readHash = AccessTools.Method(typeof(IReadMessage), nameof(IReadMessage.ReadUInt32));
        var native = AccessTools.DeclaredMethod(Manager, "ReadEvent");
        var custom = AccessTools.DeclaredMethod(typeof(GameMain).Assembly.GetType("Barotrauma.PluginData"), "ReadClientEvent");
        foreach (var instruction in instructions)
        {
            yield return instruction;
            if (instruction.Calls(readHash))
            {
                yield return new CodeInstruction(OpCodes.Dup);
                yield return new CodeInstruction(OpCodes.Stloc, hash);
            }
            else if (instruction.Calls(native) || instruction.Calls(custom))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(Manager, "tempEntityList"));
                yield return new CodeInstruction(OpCodes.Ldloc, hash);
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(NetworkMetrics), nameof(ReadAccepted)));
            }
        }
    }

    private static void ReadAccepted(List<IServerSerializable> entities, uint hash) => Received(entities[^1], hash);
    private static void AckCleared() { if (Active is { } window) window.lastAck = 0; }
    private static void Disconnected() => Active?.Stop();
#endif

    private static void Received(INetSerializable entity, uint hash)
    {
        if (Active is not { } window) return;
        window.received++;
        window.Count(entity, null, hash);
    }

    private void Count(INetSerializable entity, NetEntityEvent.IData? data, uint hash)
    {
        string type = entity.GetType().Name;
        string identifier = entity switch { Item i => i.Prefab.Identifier.Value, Character c => c.SpeciesName.Value,
            Structure s => s.Prefab.Identifier.Value, Hull => "hull", _ => type };
        var key = (type, identifier, data?.GetType().Name ?? (hash == 0 ? "native" : "event"), hash);
        if (groups.TryGetValue(key, out long count)) groups[key] = count + 1;
        else if (groups.Count < 512) groups.Add(key, 1);
        else other++;
    }
}
