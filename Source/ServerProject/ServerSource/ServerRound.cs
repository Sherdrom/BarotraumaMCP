using Barotrauma;
using Barotrauma.Networking;

namespace BarotraumaMCP;

internal static class ServerRound
{
    internal static object Start(SubmarineInfo sub)
    {
        var lobby = GameMain.NetLobbyScreen;
        lobby.SelectedSub = sub;
        lobby.SelectedModeIdentifier = GameModePreset.Sandbox.Identifier;
        var result = GameMain.Server.TryStartGame();
        if (result != GameServer.TryStartGameResult.Success) throw new ApiError(409, "Server could not start the round: " + result);
        return new { submarine = sub.Name, startRequested = true, inRound = Plugin.InRound };
    }
}
