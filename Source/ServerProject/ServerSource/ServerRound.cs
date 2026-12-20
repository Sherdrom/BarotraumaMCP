using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using HarmonyLib;

namespace BarotraumaMCP;

internal static class ServerRound
{
    internal static void Patch(Harmony harmony) =>
        harmony.Patch(AccessTools.DeclaredMethod(typeof(GameServer), nameof(GameServer.Update), [typeof(float)]),
            transpiler: new HarmonyMethod(typeof(ServerRound), nameof(KeepEmptyRound)));

    private static IEnumerable<CodeInstruction> KeepEmptyRound(IEnumerable<CodeInstruction> instructions)
    {
        // GameServer.Update uses connectedClients.All(...) for isCrewDown. All is true on an empty roster.
        var code = instructions.ToList();
        var all = Enumerable.All<Client>;
        if (code.Where(i => i.Calls(all.Method)).ToArray() is [var check])
            check.operand = AccessTools.DeclaredMethod(typeof(ServerRound), nameof(IsCrewDown));
        else
            PluginServiceProvider.GetService<IDebugConsole>().AddWarning(
                "Could not identify the crew-down check in GameServer.Update. Empty rounds may end automatically.");
        return code;
    }

    private static bool IsCrewDown(IEnumerable<Client> clients, Func<Client, bool> isDown) =>
        clients.Any() && clients.All(isDown);

    internal static object Start(SubmarineInfo sub, string mode, string? seed)
    {
        var lobby = GameMain.NetLobbyScreen;
        if (mode == "test") throw new ApiError(409, "TestMode requires a single-player client.");
        if (mode == "mission" && !MissionPrefab.Prefabs.Any(p => !p.CampaignOnly && lobby.MissionTypes.Contains(p.Type) &&
            MissionPrefab.CoOpMissionClasses.ContainsValue(p.MissionClass)))
            throw new ApiError(409, "Select an available co-op mission type in the server lobby.");
        var preset = mode == "mission" ? GameModePreset.Mission : GameModePreset.Sandbox;
        var voters = GameMain.Server.ConnectedClients;
        if (Voting.HighestVoted<GameModePreset>(VoteType.Mode, voters) is { } votedMode && votedMode != preset ||
            Voting.HighestVoted<SubmarineInfo>(VoteType.Sub, voters) is { } votedSub && votedSub != sub)
            throw new ApiError(409, "Lobby votes selected a different mode or submarine.");
        var previousSub = lobby.SelectedSub;
        var previousMode = lobby.SelectedModeIdentifier;
        string previousSeed = lobby.LevelSeed;
        lobby.SelectedSub = sub;
        lobby.SelectedModeIdentifier = preset.Identifier;
        if (seed != null) lobby.LevelSeed = seed;
        var result = GameMain.Server.TryStartGame();
        if (result != GameServer.TryStartGameResult.Success)
        {
            lobby.SelectedSub = previousSub;
            lobby.SelectedModeIdentifier = previousMode;
            lobby.LevelSeed = previousSeed;
            throw new ApiError(409, "Server could not start the round: " + result);
        }
        return new { submarine = sub.Name, file_path = sub.FilePath, startRequested = true, mode, level_seed = lobby.LevelSeed, inRound = Plugin.InRound };
    }
}
