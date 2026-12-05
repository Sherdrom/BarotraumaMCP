using System.Net;
using System.Text.Json;
using Barotrauma;
using Barotrauma.Networking;
#if CLIENT
using HarmonyLib;
#endif

namespace BarotraumaMCP;

internal static class Multiplayer
{
#if CLIENT
    // 1.15 exposes the client but keeps its completed-handshake flag and transport internal.
    private static readonly AccessTools.FieldRef<GameClient, bool> Handshake = AccessTools.FieldRefAccess<GameClient, bool>("connected");
    private static readonly AccessTools.FieldRef<GameClient, bool> Cancelled = AccessTools.FieldRefAccess<GameClient, bool>("connectCancelled");
    private static readonly System.Reflection.PropertyInfo Peer = AccessTools.Property(typeof(GameClient), "ClientPeer");
    private static readonly System.Reflection.FieldInfo Password = AccessTools.Field(Peer.PropertyType, "AutomaticallyAttemptedPassword");
    private static object? passwordPeer;
    private static string? credential;

    internal static bool Connected => GameMain.Client is { } client && Handshake(client);
    internal static bool Connecting => GameMain.Client is { } client && !Handshake(client) && !Cancelled(client);
    internal static ushort? LocalCharacterId => Character.Controlled?.ID;

    // The native auto-attempt field ignores whitespace. Supply the exact credential once at the salted send.
    internal static void SupplyPassword(object __instance, ref string password)
    {
        if (credential == null || !ReferenceEquals(passwordPeer, __instance)) return;
        password = credential;
        ClearPassword();
    }

    internal static void ClearPassword()
    {
        if (passwordPeer != null) Password.SetValue(passwordPeer, string.Empty);
        passwordPeer = null;
        credential = null;
    }

    internal static void CheckPassword()
    {
        if (passwordPeer != null && (!Connecting || !ReferenceEquals(passwordPeer, Peer.GetValue(GameMain.Client)))) ClearPassword();
    }

    internal static object Connect(JsonElement a)
    {
        if (!Plugin.AtMenu || GameMain.Client != null) throw new ApiError(409, "Connect requires an idle client at the main menu.");
        var (host, port) = Catalog.ServerAddress(a.Text("endpoint", "127.0.0.1:27015"));
        if (!LidgrenAddress.Parse(host).TryUnwrap(out var address) && !LidgrenAddress.ParseHostName(host).TryUnwrap(out address))
            throw new ArgumentException("Cannot resolve endpoint host.");
        if (!Endpoint.Parse(new IPEndPoint(address.NetAddress, port).ToString()).TryUnwrap(out var endpoint))
            throw new ArgumentException("Invalid endpoint.");
        string saved = MultiplayerPreferences.Instance?.PlayerName ?? "";
        string name = a.Text("name", string.IsNullOrWhiteSpace(saved) ? "Player" : saved);
        var client = new GameClient(name, endpoint, endpoint.StringRepresentation, Option<int>.None());
        GameMain.Client = client;
        if (a.TryGetProperty("password", out var password) && !string.IsNullOrEmpty(password.GetString()))
        {
            passwordPeer = Peer.GetValue(client);
            credential = password.GetString();
            Password.SetValue(passwordPeer, "MCP");
        }
        return new { connected = Connected, connecting = Connecting };
    }
#else
    internal static bool Connected => GameMain.Server != null;
    internal static bool Connecting => false;
    internal static ushort? LocalCharacterId => null;
#endif

    internal static int Count => Connected ? GameMain.NetworkMember.ConnectedClients.Count : 0;

    internal static object Clients()
    {
        if (!Connected) throw new ApiError(409, "An active multiplayer connection is required.");
        var clients = GameMain.NetworkMember.ConnectedClients.Select(c => new
        {
            clientId = c.SessionId, name = c.Name, team = c.TeamID.ToString(), ping = c.Ping,
            inGame = c.InGame, hasPermissions = c.HasPermissions,
#if CLIENT
            characterId = c.CharacterID == 0 ? (ushort?)null : c.CharacterID,
            isOwner = c.IsOwner, isLocal = c.SessionId == GameMain.Client.SessionId
#else
            characterId = c.Character?.ID, isOwner = c.Connection != null && c.Connection == GameMain.Server.OwnerConnection
#endif
        }).ToArray();
        return new { clients, count = clients.Length };
    }
}
