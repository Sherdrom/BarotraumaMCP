using System.Text.Json;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace BarotraumaMCP;

internal static class Sandbox
{
    internal static object Execute(string tool, JsonElement a, ConsoleLog log)
    {
        if (!GameMain.IsSingleplayer) throw new ApiError(409, "Sandbox tools require single-player.");
        if (tool == "run_console_command")
        {
            long cursor = log.Latest;
            ConsoleLog.Command(a.Text("command"));
            return log.Slice(cursor);
        }
        if (tool == "start_sub_test")
        {
            if (!Plugin.AtMenu) throw new ApiError(409, "Return to the main menu before starting a test round.");
            string name = a.Text("submarine", "Dugong");
            var sub = SubmarineInfo.SavedSubmarines.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ApiError(404, "Submarine not found: " + name);
            try
            {
                var session = new GameSession(sub, CampaignDataPath.Empty, GameModePreset.TestMode, CampaignSettings.Empty);
                GameMain.GameScreen.Select();
                session.StartRound(null, false);
                if (!session.IsRunning) throw new ApiError(409, "Test round failed to start. Read get_console_logs.");
                return new { submarine = sub.Name, inRound = true };
            }
            catch { if (GameMain.GameSession != null) GameMain.QuitToMainMenu(save: false); throw; }
        }
        if (!Plugin.InRound || GameMain.GameSession.RoundEnding) throw new ApiError(409, "Start a single-player test round first.");
        if (tool == "end_round")
        {
            bool campaign = GameMain.GameSession.Campaign != null;
            if (campaign && (!Level.IsLoadedFriendlyOutpost || GameMain.GameSession.DisallowSaving || GameMain.GameSession.Campaign!.CrewDead))
                throw new ApiError(409, "The campaign cannot save and quit here. Return to the menu manually or save at a friendly outpost.");
            GameMain.QuitToMainMenu(save: campaign);
            return new { mainMenu = Plugin.AtMenu };
        }
        if (tool == "set_component_field") return Inspect.SetField(a);
        var player = Character.Controlled;
        bool hasCoords = a.TryGetProperty("x", out _);
        if (hasCoords != a.TryGetProperty("y", out _)) throw new ArgumentException("Supply x and y together.");
        if (!hasCoords && player == null) throw new ApiError(409, "No controlled character. Supply world coordinates.");
        var position = hasCoords ? new Vector2(a.Number("x", 0), a.Number("y", 0)) : player!.WorldPosition;
        if (tool == "spawn_character")
        {
            if (!hasCoords) position += new Vector2(a.Number("offset_x", 150), a.Number("offset_y", 0));
            string species = a.Text("species"), team = a.Text("team", "None");
            if (team is not ("FriendlyNPC" or "None" or "Team1")) throw new ArgumentException("Unknown team.");
            if (CharacterPrefab.FindBySpeciesName(species.ToIdentifier()) == null) throw new ApiError(404, "Unknown species.");
            var c = Character.Create(species.ToIdentifier(), position, Guid.NewGuid().ToString("N"));
            if (c == null) throw new ApiError(409, "Character creation failed.");
            c.TeamID = Enum.Parse<CharacterTeamType>(team);
            return new { id = c.ID, name = c.Name, species = c.SpeciesName.Value, team, position = Inspect.XY(c.WorldPosition) };
        }
        string identifier = a.Text("identifier"), target = a.Text("target", "player_inventory");
        if (target is not ("player_hand" or "player_inventory" or "world")) throw new ArgumentException("Unknown item target.");
        if (target != "world" && player?.Inventory == null) throw new ApiError(409, "No player inventory.");
        var prefab = ItemPrefab.Prefabs.Find(p => p.Identifier == identifier) ?? throw new ApiError(404, "Unknown item prefab.");
        float condition = a.Number("condition", 100);
        if (condition is < 0 or > 100) throw new ArgumentException("condition is a percentage from 0 to 100.");
        int quality = a.Int("quality", 0, 0, 3);
        var subAtPoint = Hull.FindHull(position, useWorldCoordinates: true)?.Submarine;
        var item = new Item(prefab, position - (subAtPoint?.Position ?? Vector2.Zero), subAtPoint);
        try
        {
            item.Quality = quality;
            item.Condition = item.MaxCondition * (condition / 100);
            if (target != "world")
            {
                var slots = target == "player_hand" ? item.AllowedSlots.Where(s => (s & CharacterInventory.HandSlots) != 0) : CharacterInventory.AnySlot;
                if (!player!.Inventory.TryPutItem(item, player, slots) || (target == "player_hand" && !player.HeldItems.Contains(item)))
                    throw new ApiError(409, "No compatible free slot.");
            }
            return new { id = item.ID, name = item.Name, position = Inspect.XY(item.WorldPosition), container = item.ParentInventory?.Owner?.ID,
                quality = item.Quality, condition = item.ConditionPercentage };
        }
        catch { item.Remove(); throw; }
    }
}
