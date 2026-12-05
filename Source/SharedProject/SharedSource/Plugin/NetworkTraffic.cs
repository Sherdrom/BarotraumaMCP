using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma.Networking;
using HarmonyLib;

namespace BarotraumaMCP;

internal sealed class NetworkTraffic
{
    private sealed class Udp(object peer)
    {
        internal readonly object Peer = peer;
        internal long SentBytes, ReceivedBytes, SentPackets, ReceivedPackets, Resent;
    }

    // Lidgren's network thread may still be returning from a socket call during stop/reset.
    private static volatile Udp? udp;
    private object? peer;
    private FieldInfo? sentField, receivedField;
    private long sentBase, receivedBase;
    private (long Sent, long Received, long? SentPackets, long? ReceivedPackets, long? Resent) frozen;

    internal static NetworkTraffic? Open(NetworkMember member, Action<MethodInfo, HarmonyMethod> patch)
    {
#if CLIENT
        var peer = AccessTools.Property(typeof(GameClient), "ClientPeer").GetValue(member);
        const string lidgren = "LidgrenClientPeer", netField = "netClient";
#else
        var peer = AccessTools.Property(typeof(GameServer), "ServerPeer").GetValue(member);
        const string lidgren = "LidgrenServerPeer", netField = "netServer";
#endif
        if (peer == null) return null;
        var type = peer.GetType();
        if (type.Name != lidgren)
        {
            // Native P2P client/owner peers expose byte totals only.
            if (type.Name is not ("P2PClientPeer" or "P2POwnerPeer")) return null;
            return new NetworkTraffic { peer = peer, sentField = AccessTools.Field(type, "sentBytes"),
                receivedField = AccessTools.Field(type, "receivedBytes") };
        }
        var field = AccessTools.Field(type, netField);
        if (field.GetValue(peer) is not { } native) return null;
        var assembly = field.FieldType.Assembly;
        var net = assembly.GetType("Lidgren.Network.NetPeer", true)!;
        var reliable = assembly.GetType("Lidgren.Network.NetReliableSenderChannel", true)!;
        // Release builds omit calls to Net{Peer,Connection}Statistics. Count completed datagrams
        // at the three native socket call sites and reliable requeues at their two call sites.
        var transpiler = new HarmonyMethod(typeof(NetworkTraffic), nameof(Observe));
        foreach (string method in new[] { "SendPacket", "SendMTUPacket", "ReceiveSocketData" })
            patch(AccessTools.DeclaredMethod(net, method), transpiler);
        foreach (string method in new[] { "SendQueuedMessages", "ReceiveAcknowledge" })
            patch(AccessTools.DeclaredMethod(reliable, method), transpiler);
        return new NetworkTraffic { peer = native };
    }

    private static IEnumerable<CodeInstruction> Observe(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        bool matched = false;
        foreach (var instruction in instructions)
        {
            yield return instruction;
            if (instruction.operand is not MethodInfo method) continue;
            if (method.DeclaringType == typeof(Socket) && method.Name is nameof(Socket.SendTo) or nameof(Socket.ReceiveFrom))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(NetworkTraffic),
                    method.Name == nameof(Socket.SendTo) ? nameof(Sent) : nameof(Received)));
                matched = true;
            }
            else if (method.Name == "QueueSendMessage" && method.DeclaringType?.FullName == "Lidgren.Network.NetConnection")
            {
                var connection = AccessTools.Field(original.DeclaringType, "m_connection");
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldfld, connection);
                yield return new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(connection.FieldType, "m_peer"));
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(NetworkTraffic), nameof(Resent)));
                matched = true;
            }
        }
        if (!matched) throw new MissingMethodException("Network traffic call site missing in " + original.Name);
    }

    private static int Sent(int bytes, object peer)
    {
        if (udp is { } counters && peer == counters.Peer)
        {
            lock (counters) { counters.SentBytes += bytes; counters.SentPackets++; }
        }
        return bytes;
    }

    private static int Received(int bytes, object peer)
    {
        if (udp is { } counters && peer == counters.Peer)
        {
            lock (counters) { counters.ReceivedBytes += bytes; counters.ReceivedPackets++; }
        }
        return bytes;
    }

    private static void Resent(object peer)
    {
        if (udp is { } counters && peer == counters.Peer) lock (counters) counters.Resent++;
    }

    internal void Reset()
    {
        if (peer == null)
        {
            frozen = frozen.SentPackets.HasValue ? (0, 0, 0, 0, 0) : default;
            return;
        }
        if (sentField == null) udp = new Udp(peer);
        else
        {
            sentBase = (long)sentField.GetValue(peer)!;
            receivedBase = (long)receivedField!.GetValue(peer)!;
        }
    }

    private (long Sent, long Received, long? SentPackets, long? ReceivedPackets, long? Resent) Read()
    {
        if (peer == null) return frozen;
        if (udp is { } u)
        {
            lock (u) return (u.SentBytes, u.ReceivedBytes, u.SentPackets, u.ReceivedPackets, u.Resent);
        }
        return ((long)sentField!.GetValue(peer)! - sentBase, (long)receivedField!.GetValue(peer)! - receivedBase, null, null, null);
    }

    internal object Snapshot(double seconds)
    {
        var v = Read();
        return new { sentBytesDelta = v.Sent, receivedBytesDelta = v.Received, sentPacketsDelta = v.SentPackets,
            receivedPacketsDelta = v.ReceivedPackets, resentMessagesDelta = v.Resent,
            sentBytesPerSec = seconds > 0 ? v.Sent / seconds : 0, receivedBytesPerSec = seconds > 0 ? v.Received / seconds : 0 };
    }

    internal void Stop()
    {
        frozen = Read();
        udp = null;
        peer = null;
        sentField = receivedField = null;
    }
}
