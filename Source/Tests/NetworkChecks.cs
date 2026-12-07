using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;

namespace Smoke;

internal static class NetworkChecks
{
    private sealed class PluginEvent : NetEntityEvent.IData { }

    internal static void Client(Func<string, object?, JsonElement> call, Hull hull, Dictionary<ushort, Entity> entities)
    {
        var client = GameMain.Client;
        var peerSlot = AccessTools.Property(typeof(GameClient), "ClientPeer");
        var lidgren = typeof(GameClient).Assembly.GetType("Barotrauma.Networking.LidgrenClientPeer", true)!;
        var nativeField = AccessTools.Field(lidgren, "netClient");
        var native = RuntimeHelpers.GetUninitializedObject(nativeField.FieldType);
        var wrapper = RuntimeHelpers.GetUninitializedObject(lidgren);
        nativeField.SetValue(wrapper, native);
        peerSlot.SetValue(client, wrapper);
        JsonElement Metrics(string action, bool reset = false) => call("network_metrics", new { action, reset });
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 1000 };
        using var remote = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        remote.Client.ReceiveTimeout = 1000;
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var netPeer = native.GetType().BaseType!;
        AccessTools.Field(netPeer, "m_socket").SetValue(native, socket);
        AccessTools.Field(netPeer, "m_sendBuffer").SetValue(native, new byte[32]);
        AccessTools.Field(netPeer, "m_receiveBuffer").SetValue(native, new byte[32]);
        AccessTools.Field(netPeer, "m_senderRemote").SetValue(native, new IPEndPoint(IPAddress.Any, 0));

        const ushort id = 60502;
        AccessTools.Field(typeof(Entity), "ID").SetValue(hull, id);
        entities.Add(id, hull);
        try
        {
            client.LastSentEntityEventID = 65534;
            Metrics("start");
            var sender = new IPEndPoint(IPAddress.Any, 0);
            AccessTools.DeclaredMethod(netPeer, "SendPacket").Invoke(native, [13, remote.Client.LocalEndPoint, 1, false]);
            Program.Check(remote.Receive(ref sender).Length == 13, "native Lidgren datagram reaches loopback receiver");
            remote.Send(new byte[3], 3, (IPEndPoint)socket.LocalEndPoint!);
            AccessTools.DeclaredMethod(netPeer, "ReceiveSocketData").Invoke(native, [0d]);

            // Advance the native reliable channel twice without an ACK. Only the second send is a retransmission.
            var connectionType = netPeer.Assembly.GetType("Lidgren.Network.NetConnection", true)!;
            var connection = RuntimeHelpers.GetUninitializedObject(connectionType);
            AccessTools.Field(connectionType, "m_peer").SetValue(connection, native);
            AccessTools.Field(connectionType, "m_currentMTU").SetValue(connection, 32);
            var channelType = netPeer.Assembly.GetType("Lidgren.Network.NetReliableSenderChannel", true)!;
            var channel = AccessTools.Constructor(channelType, [connectionType, typeof(int)]).Invoke([connection, 8]);
            var messageType = netPeer.Assembly.GetType("Lidgren.Network.NetOutgoingMessage", true)!;
            AccessTools.DeclaredMethod(channelType, "Enqueue").Invoke(channel, [Activator.CreateInstance(messageType, true)]);
            var sendQueued = AccessTools.DeclaredMethod(channelType, "SendQueuedMessages");
            sendQueued.Invoke(channel, [1d]);
            sendQueued.Invoke(channel, [2d]);

            var type = typeof(GameClient).Assembly.GetType("Barotrauma.Networking.ClientEntityEventManager", true)!;
            var manager = Activator.CreateInstance(type, client)!;
            var create = AccessTools.DeclaredMethod(type, "CreateEvent");
            var status = Activator.CreateInstance(typeof(Hull).GetNestedType("StatusEventData", BindingFlags.NonPublic)!)!;
            typeof(Hull).GetProperty("FireSources")!.SetValue(hull, new List<FireSource>());
            foreach (string name in new[] { "remoteBackgroundSections", "remoteDecals" })
            {
                var field = AccessTools.Field(typeof(Hull), name);
                field.SetValue(hull, Activator.CreateInstance(field.FieldType));
            }
            create.Invoke(manager, [hull, status, false, default(Option<uint>)]);
            create.Invoke(manager, [hull, status, false, default(Option<uint>)]);
            var queued = ((IEnumerable<NetEntityEvent>)AccessTools.Field(type, "events").GetValue(manager)!).ToList();
            AccessTools.DeclaredMethod(typeof(NetEntityEventManager), "Write").Invoke(manager, [new WriteOnlyMessage(), queued, null, null]);
            var body = new WriteOnlyMessage();
            body.WriteRangedInteger((int)Hull.EventType.Status, (int)Hull.EventType.MinValue, (int)Hull.EventType.MaxValue);
            body.WriteRangedSingle(75, 0, 100, 8);
            body.WriteSingle(0);
            body.WriteRangedInteger(0, 0, Hull.MaxFireSources);
            body.WritePadBits();
            var packet = new ReadWriteMessage();
            packet.WriteUInt16(1);
            packet.WriteByte(1);
            packet.WriteUInt16(id);
            packet.WriteUInt32(0);
            packet.WriteVariableUInt32((uint)body.LengthBytes);
            packet.WriteBytes(body.Buffer, 0, body.LengthBytes);
            for (int i = 0; i < 2; i++)
            {
                packet.BitPosition = 0;
                AccessTools.DeclaredMethod(type, "Read").Invoke(manager, [ServerNetSegment.EntityEvent, packet, 0f]);
            }
            client.LastSentEntityEventID = 1;
            var result = Metrics("read");
            var flow = result.GetProperty("transport");
            Program.Check(result.GetProperty("role").ValueEquals("client") && result.GetProperty("ping").GetInt32() == 17 &&
                result.GetProperty("lastSentEntityEventIdDelta").GetInt64() == 3 && flow.GetProperty("sentBytesDelta").GetInt64() == 13 &&
                flow.GetProperty("receivedBytesDelta").GetInt64() == 3 && flow.GetProperty("sentPacketsDelta").GetInt64() == 1 &&
                flow.GetProperty("receivedPacketsDelta").GetInt64() == 1 && flow.GetProperty("resentMessagesDelta").GetInt64() == 1 &&
                flow.GetProperty("sentBytesPerSec").GetDouble() > 0 && flow.GetProperty("receivedBytesPerSec").GetDouble() > 0,
                "client ping, wrapping ACK, loopback packet/byte rates and one native reliable resend");
            Program.Check(result.GetProperty("createdEvents").GetInt64() == 1 && result.GetProperty("sentEvents").GetInt64() == 1 &&
                result.GetProperty("receivedEvents").GetInt64() == 1 && result.GetProperty("topEvents")[0].GetProperty("count").GetInt64() == 2,
                "client counts accepted create, committed write and nonduplicate receive");
            client.LastSentEntityEventID = 65535;
            Program.Check(Metrics("read").GetProperty("lastSentEntityEventIdDelta").GetInt64() == 3, "stale ACK after wrap leaves the client delta unchanged");
            client.LastSentEntityEventID = 2;
            Program.Check(Metrics("read").GetProperty("lastSentEntityEventIdDelta").GetInt64() == 4, "subsequent ACK advances from the newest observed sequence");
            result = Metrics("read", reset: true);
            Program.Check(result.GetProperty("transport").GetProperty("receivedBytesDelta").GetInt64() == 0 &&
                result.GetProperty("lastSentEntityEventIdDelta").GetInt64() == 0, "client reset rebaselines UDP and ACKs");
            for (uint package = 1; package <= 513; package++)
                create.Invoke(manager, [hull, new PluginEvent(), false, Option<uint>.Some(package)]);
            result = Metrics("read");
            Program.Check(result.GetProperty("createdEvents").GetInt64() == 513 && result.GetProperty("otherEvents").GetInt64() == 1 &&
                result.GetProperty("truncated").GetBoolean() && result.GetProperty("topEvents").GetArrayLength() == 20, "plugin entity events share a bounded 512-key ranking");
            AccessTools.Field(typeof(GameClient), "connected").SetValue(client, false);
            result = Metrics("read");
            Program.Check(!result.GetProperty("active").GetBoolean() && result.GetProperty("transport").ValueKind == JsonValueKind.Null &&
                Harmony.GetPatchInfo(AccessTools.DeclaredMethod(netPeer, "SendPacket"))?.Transpilers.Count is null or 0,
                "disconnect freezes client sampling and releases transport hooks");
        }
        finally
        {
            Metrics("stop");
            entities.Remove(id);
            peerSlot.SetValue(client, null);
            AccessTools.Field(typeof(GameClient), "connected").SetValue(client, true);
        }
    }
}
