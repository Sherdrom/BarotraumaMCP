using System.Reflection;
using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace BarotraumaMCP;

internal static class Sandbox
{
    internal static object Execute(string tool, JsonElement a, ConsoleLog log, string workspace)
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
#if SERVER
            string mode = a.Text("mode", "sandbox");
            if (mode == "test") throw new ApiError(409, "TestMode requires a single-player client.");
#else
            string mode = a.Text("mode", "test");
            if (mode == "mission") throw new ApiError(409, "Mission requires a multiplayer server lobby.");
#endif
            bool ending = Plugin.InRound;
            if (ending)
            {
                if (!a.Flag("end_round_first")) throw new ApiError(409, "Return to the main menu before starting a test round, or set end_round_first: true.");
                if (GameMain.GameSession.RoundEnding) throw new ApiError(409, "Wait for the current round to finish ending.");
                EnsureCanEndRound();
            }
            else if (!Plugin.AtMenu) throw new ApiError(409, "Return to the main menu before starting a test round.");
            var sub = ResolveSubmarine(a, workspace);
            if (ending)
            {
                EndRound();
                if (!Plugin.AtMenu) throw new ApiError(409, "Return to the main menu before starting a test round.");
            }
            string? seed = a.TryGetProperty("level_seed", out var levelSeed) ? levelSeed.GetString() : null;
#if SERVER
            return ServerRound.Start(sub, mode, seed);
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
                return new { submarine = sub.Name, file_path = sub.FilePath, inRound = true, mode, level_seed = Level.Loaded?.Seed };
            }
            catch { if (GameMain.GameSession != null) GameMain.QuitToMainMenu(save: false); throw; }
#endif
        }
        if (!Plugin.InRound || GameMain.GameSession.RoundEnding) throw new ApiError(409, "Start a test round first.");
        if (tool == "end_round")
        {
            EnsureCanEndRound();
            EndRound();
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
            var c = CreateCharacter(species.ToIdentifier(), position, Guid.NewGuid().ToString("N"));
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

    private static void EnsureCanEndRound()
    {
#if CLIENT
        bool campaign = GameMain.GameSession.Campaign != null;
        if (campaign && (!Level.IsLoadedFriendlyOutpost || GameMain.GameSession.DisallowSaving || GameMain.GameSession.Campaign!.CrewDead))
            throw new ApiError(409, "The campaign cannot save and quit here. Return to the menu manually or save at a friendly outpost.");
#endif
    }

    private static void EndRound()
    {
#if SERVER
        GameMain.Server.EndGame();
#else
        GameMain.QuitToMainMenu(save: GameMain.GameSession.Campaign != null);
#endif
    }

    private static SubmarineInfo ResolveSubmarine(JsonElement a, string workspace)
    {
        if (a.TryGetProperty("sub_path", out _))
        {
            string path = ResolveSubPath(a.Text("sub_path"), workspace);
            if (!File.Exists(path)) throw new ApiError(404, "Submarine file not found: " + path);
            var loaded = new SubmarineInfo(path);
            if (loaded.IsFileCorrupted || loaded.SubmarineElement == null)
                throw new ApiError(409, "Submarine file is corrupted or invalid: " + path);
            return loaded;
        }
        string name = a.Text("submarine", "Dugong");
        bool refresh = a.Flag("refresh");
        if (refresh) SubmarineInfo.RefreshSavedSubs();
        var sub = SubmarineInfo.SavedSubmarines.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiError(404, "Submarine not found: " + name);
        if (refresh && !string.IsNullOrEmpty(sub.FilePath) && File.Exists(sub.FilePath))
        {
            string filePath = sub.FilePath;
            SubmarineInfo.RefreshSavedSub(filePath);
            sub = SubmarineInfo.SavedSubmarines.FirstOrDefault(s => string.Equals(s.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
                ?? throw new ApiError(409, "Failed to reload submarine file: " + filePath);
            if (sub.IsFileCorrupted || sub.SubmarineElement == null)
                throw new ApiError(409, "Submarine file is corrupted or invalid: " + filePath);
        }
        return sub;
    }

    private static string ResolveSubPath(string raw, string workspace)
    {
        if (!raw.EndsWith(".sub", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("sub_path must end with .sub.");
        string gameDir = Path.GetFullPath(Path.Combine(workspace, "..", ".."));
        string input = Path.GetFullPath(raw, gameDir);
        string temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var roots = new List<string>();
        void AddRoot(string candidate)
        {
            if (string.IsNullOrEmpty(candidate)) return;
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            roots.Add(full);
            if (new DirectoryInfo(full).ResolveLinkTarget(true)?.FullName is { } resolved)
                roots.Add(Path.TrimEndingDirectorySeparator(resolved));
            if (OperatingSystem.IsMacOS() && full.StartsWith("/var/", StringComparison.Ordinal))
                roots.Add("/private" + full);
        }
        AddRoot(gameDir);
        AddRoot(workspace);
        AddRoot(temp);
        if (!OperatingSystem.IsWindows()) AddRoot("/tmp");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string root = roots.FirstOrDefault(r => input.StartsWith(r + Path.DirectorySeparatorChar, comparison))
            ?? throw new ArgumentException("sub_path must be inside the game directory or temp directory.");
        return Paths.Within(root, Path.GetRelativePath(root, input));
    }

    // Barotrauma 1.15.40.0 appended an optional parameter to Character.Create; resolve at runtime to stay binary-compatible across 1.15.x.
    private static readonly (MethodInfo Method, object?[] Defaults) CreateCharacterMethod = ResolveCreateCharacter();

    private static (MethodInfo, object?[]) ResolveCreateCharacter()
    {
        var method = typeof(Character).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == nameof(Character.Create) &&
                m.GetParameters() is { Length: >= 3 } p &&
                p[0].ParameterType == typeof(Identifier) &&
                p[1].ParameterType == typeof(Vector2) &&
                p[2].ParameterType == typeof(string) &&
                p.Skip(3).All(x => x.HasDefaultValue));
        return (method, method.GetParameters().Select(p => p.DefaultValue).ToArray());
    }

    private static Character? CreateCharacter(Identifier species, Vector2 position, string seed)
    {
        var args = (object?[])CreateCharacterMethod.Defaults.Clone();
        args[0] = species;
        args[1] = position;
        args[2] = seed;
        return (Character?)CreateCharacterMethod.Method.Invoke(null, BindingFlags.DoNotWrapExceptions, null, args, null);
    }
}
