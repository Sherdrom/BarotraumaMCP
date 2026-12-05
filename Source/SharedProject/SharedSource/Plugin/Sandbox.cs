using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace BarotraumaMCP;

internal static class Sandbox
{
    internal static object Execute(string tool, JsonElement a, ConsoleLog log)
    {
        if (tool == "run_console_command")
        {
            long cursor = log.Latest;
            ConsoleLog.Command(a.Text("command"));
            return log.Slice(cursor);
        }
#if CLIENT
        if (!GameMain.IsSingleplayer) throw new ApiError(409, "Sandbox tools require single-player.");
#endif
        if (tool == "start_sub_test")
        {
            if (!Plugin.AtMenu) throw new ApiError(409, "Return to the main menu before starting a test round.");
#if CLIENT
            string mode = a.Text("mode", "test");
            if (mode == "mission") throw new ApiError(409, "Mission requires a multiplayer server lobby.");
#endif
            string name = a.Text("submarine", "Dugong");
            var sub = SubmarineInfo.SavedSubmarines.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ApiError(404, "Submarine not found: " + name);
            string? seed = a.TryGetProperty("level_seed", out var levelSeed) ? levelSeed.GetString() : null;
#if SERVER
            return ServerRound.Start(sub, a.Text("mode", "sandbox"), seed);
#else
            var preset = mode == "test" ? GameModePreset.TestMode : GameModePreset.DevSandbox;
            try
            {
                var session = new GameSession(sub, CampaignDataPath.Empty, preset, CampaignSettings.Empty, seed);
                GameMain.GameScreen.Select();
                if (mode == "test" && seed == null) session.StartRound(null, false);
                else session.StartRound(seed ?? ToolBox.RandomSeed(8));
                if (!session.IsRunning) throw new ApiError(409, "Test round failed to start. Read get_console_logs.");
                if (mode == "sandbox")
                {
                    var crew = session.CrewManager ?? throw new ApiError(409, "Sandbox crew manager is unavailable.");
                    foreach (var job in JobPrefab.Prefabs)
                        for (int i = 0; i < job.InitialCount; i++)
                            crew.AddCharacterInfo(new CharacterInfo(CharacterPrefab.HumanSpeciesName, jobOrJobPrefab: job));
                    crew.InitSinglePlayerRound();
                }
                return new { submarine = sub.Name, inRound = true, mode, level_seed = Level.Loaded?.Seed };
            }
            catch { if (GameMain.GameSession != null) GameMain.QuitToMainMenu(save: false); throw; }
#endif
        }
        if (!Plugin.InRound || GameMain.GameSession.RoundEnding) throw new ApiError(409, "Start a test round first.");
        if (tool == "end_round")
        {
#if SERVER
            GameMain.Server.EndGame();
#else
            bool campaign = GameMain.GameSession.Campaign != null;
            if (campaign && (!Level.IsLoadedFriendlyOutpost || GameMain.GameSession.DisallowSaving || GameMain.GameSession.Campaign!.CrewDead))
                throw new ApiError(409, "The campaign cannot save and quit here. Return to the menu manually or save at a friendly outpost.");
            GameMain.QuitToMainMenu(save: campaign);
#endif
            return new { mainMenu = Plugin.AtMenu };
        }
        if (tool == "set_component_field") return Inspect.SetField(a);
        if (tool == "set_hull_state") return Scene.HullState(a);
        if (tool == "set_character_state") return Scene.CharacterState(a);
        if (tool == "cleanup_entities") return Scene.Cleanup(a);
        bool hasActor = a.TryGetProperty("characterId", out var actorId);
        var actor = hasActor
            ? (Entity.FindEntityByID(actorId.GetUInt16()) is Character { Removed: false } found ? found : throw new ApiError(404, "Character not found."))
            : Character.Controlled;
        Item? container = a.TryGetProperty("containerEntityId", out var containerId)
            ? (Entity.FindEntityByID(containerId.GetUInt16()) is Item { Removed: false } box ? box : throw new ApiError(404, "Container item not found."))
            : null;
        bool hasCoords = a.TryGetProperty("x", out _);
        if (hasCoords != a.TryGetProperty("y", out _)) throw new ArgumentException("Supply x and y together.");
        if (!hasCoords && actor == null && container == null)
            throw new ApiError(409, tool == "spawn_character"
                ? "No controlled character. Supply characterId or world coordinates."
                : "No controlled character. Supply characterId, world coordinates or a container.");
        var position = hasCoords ? new Vector2(a.Number("x", 0), a.Number("y", 0)) : container?.WorldPosition ?? actor!.WorldPosition;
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
        string identifier = a.Text("identifier"), target = a.Text("placement", a.Text("target", "player_inventory"));
#if SERVER
        if (!a.TryGetProperty("placement", out _) && !a.TryGetProperty("target", out _) && !hasActor) target = "world";
#endif
        var wearable = target switch
        {
            "head" => InvSlotType.Head, "inner_clothes" => InvSlotType.InnerClothes, "outer_clothes" => InvSlotType.OuterClothes,
            "card" => InvSlotType.Card, "bag" => InvSlotType.Bag, _ => InvSlotType.None
        };
        if (container == null && target != "world" && actor?.Inventory == null) throw new ApiError(409, "No character inventory.");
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
            if (container != null)
            {
                if (!container.GetComponents<ItemContainer>().Any(c => c.Inventory.TryPutItem(item, actor, createNetworkEvent: false)))
                    throw new ApiError(409, "No compatible free slot in the target item.");
            }
            else if (wearable != InvSlotType.None)
            {
                var inventory = actor!.Inventory;
                int index = inventory.FindLimbSlot(wearable);
                if (index < 0 || inventory.GetItemAt(index) != null || !inventory.CanBePutInSlot(item, index) ||
                    !inventory.TryPutItem(item, index, allowSwapping: false, allowCombine: false, user: actor, createNetworkEvent: false) ||
                    inventory.GetItemAt(index) != item)
                    throw new ApiError(409, "No compatible free wearable slot.");
            }
            else if (target != "world")
            {
                var slots = target == "player_hand" ? item.AllowedSlots.Where(s => (s & CharacterInventory.HandSlots) != 0) : CharacterInventory.AnySlot;
                if (!actor!.Inventory.TryPutItem(item, actor, slots, createNetworkEvent: false) || (target == "player_hand" && !actor.HeldItems.Contains(item)))
                    throw new ApiError(409, "No compatible free slot.");
            }
#if SERVER
            Entity.Spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(item));
#endif
            return new { id = item.ID, name = item.Name, position = Inspect.XY(item.WorldPosition), container = item.ParentInventory?.Owner?.ID,
                quality = item.Quality, condition = item.ConditionPercentage };
        }
        catch { item.Remove(); throw; }
    }
}
