using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace BarotraumaMCP;

internal sealed class TestInput
{
    private Character? actor;
    private GameSession? session;
    private Vector2? aim, originalCursor, writtenCursor;
    private Entity? target;
    private AIController? suspendedAi;
    private long expires;
    private bool shooting, aiming, run, crouch, hit;
    private InputType? movement, use;
    private Item? previousItem;
    private Character? previousCharacter;
    private bool focused;
    private bool? previousIgnorePlatforms;
    private int shotsLeft;
    private Harmony? countHooks;

    internal bool Active => actor != null;
    internal void Check()
    {
        if (actor != null && (Environment.TickCount64 >= expires || !Simulation.InRoundScreen || session != GameMain.GameSession ||
#if CLIENT
            !GameMain.IsSingleplayer && actor != Character.Controlled ||
#endif
            actor.Removed || actor.IsDead || !actor.AllowInput || target?.Removed == true)) Clear();
        if (shotsLeft == 0) StopCounting();
    }

    internal object Command(JsonElement a, Harmony harmony)
    {
        Simulation.RequireRoundScreen();
        string action = a.Text("action");
        if (action == "clear") { Clear(); return new { cleared = true }; }
        var c = a.TryGetProperty("characterId", out _) ? Entity.FindEntityByID((ushort)a.Int("characterId", 0, 0, 65535)) as Character : Character.Controlled;
        if (c == null || c.Removed || c.IsDead || !c.AllowInput) throw new ApiError(409, "No able test character.");
#if CLIENT
        if (!GameMain.IsSingleplayer && c != Character.Controlled)
            throw new ApiError(409, "Multiplayer clients can only control their own character.");
#endif
        if (action is "select_slot" or "drop")
        {
            var inventory = c.Inventory ?? throw new ApiError(409, "Character has no inventory.");
            int slot = a.Int("slot", -1, 0, 11);
            int index = slot switch
            {
                -1 => -1,
                10 => inventory.FindLimbSlot(InvSlotType.RightHand),
                11 => inventory.FindLimbSlot(InvSlotType.LeftHand),
#if CLIENT
                _ when inventory.visualSlots != null => Array.FindIndex(inventory.visualSlots, s => s?.InventoryKeyIndex == slot),
#endif
                _ => Enumerable.Range(0, inventory.Capacity).Where(i => inventory.SlotTypes[i] == InvSlotType.Any).Skip(slot).DefaultIfEmpty(-1).First()
            };
            var item = slot >= 0 ? (index >= 0 ? inventory.GetItemAt(index) : null)
                : a.TryGetProperty("itemId", out var itemId) ? Entity.FindEntityByID(itemId.GetUInt16()) as Item : c.HeldItems.FirstOrDefault();
            if (item == null || item.Removed || item.GetRootInventoryOwner() != c)
                throw new ApiError(409, "No matching item in the character inventory.");
            if (action == "drop")
            {
                if (!c.CanInteractWith(item)) throw new ApiError(409, "Cannot drop this item.");
                item.Drop(c, createNetworkEvent: true);
                if (item.ParentInventory != null) throw new ApiError(409, "Item could not be dropped.");
                return new { characterId = c.ID, itemId = item.ID, dropped = true };
            }
            if (!c.HeldItems.Contains(item) && (!inventory.TryPutItem(item, c, item.AllowedSlots.Where(s => (s & CharacterInventory.HandSlots) != 0))
                || !c.HeldItems.Contains(item)))
                throw new ApiError(409, "Cannot equip the item in a hand.");
            return new { characterId = c.ID, slot, inventoryIndex = index, itemId = item.ID };
        }
        if (action == "reload")
        {
            var inventory = c.Inventory ?? throw new ApiError(409, "Character has no inventory.");
            var gun = c.HeldItems.FirstOrDefault(i => i.GetComponent<RangedWeapon>() != null) ?? throw new ApiError(409, "No held ranged weapon.");
            foreach (var container in gun.GetComponents<ItemContainer>())
            foreach (var ammo in inventory.AllItems)
            {
                if (ammo == gun || ammo.Condition <= 0 || !container.CanBeContained(ammo)) continue;
                var magazine = container.Inventory;
                // Mirror native quick-use: fill an available slot first, swap a single magazine through its source slot.
                if (magazine.TryPutItem(ammo, c) || ((magazine.Capacity == 1 || container.HasSubContainers) &&
                    magazine.GetItemsAt(0).Count() == 1 && magazine.TryPutItem(ammo, 0, allowSwapping: true, allowCombine: false, user: c)))
                    return new { characterId = c.ID, weapon = gun.ID, loaded = ammo.ID };
            }
            throw new ApiError(409, "No compatible ammunition or available magazine slot.");
        }
        if (action is not ("aim" or "shoot" or "move" or "use")) throw new ArgumentException("Unknown input action.");
        var point = a.TryGetProperty("aim", out var xy) ? new Vector2(xy.Number("x", float.NaN), xy.Number("y", float.NaN)) : (Vector2?)null;
        if (point.HasValue && (!float.IsFinite(point.Value.X) || !float.IsFinite(point.Value.Y))) throw new ArgumentException("Supply finite aim.x and aim.y.");
        Entity? follow = null;
        if (a.TryGetProperty("targetEntityId", out _))
        {
            if (point.HasValue) throw new ArgumentException("Choose aim or targetEntityId.");
            follow = Entity.FindEntityByID((ushort)a.Int("targetEntityId", 0, 0, 65535));
            if (follow == null || follow.Removed) throw new ApiError(404, "Aim target not found.");
        }
        if (action == "aim" && point == null && follow == null) throw new ArgumentException("Supply aim or targetEntityId.");
        int shots = a.Int("shots", 0, 1, 65535);
        int duration = a.Int("duration_ms", action switch { "move" => 500, "use" => 200, "shoot" when shots == 0 => 300, _ => 5000 }, 16, 5000);
        if (shots > 0 && a.TryGetProperty("duration_ms", out _)) throw new ArgumentException("Choose shots or duration_ms.");
        Check();
        var lastAim = actor == c && aiming ? aim : null;
        var lastTarget = actor == c && aiming ? target : null;
        Clear();
        if (shots > 0 && countHooks == null)
        {
            harmony.Patch(Telemetry.Fire, prefix: new HarmonyMethod(typeof(TestInput), nameof(BeforeFire)),
                postfix: new HarmonyMethod(typeof(TestInput), nameof(Launched)));
            countHooks = harmony;
        }
        aiming = action is "aim" or "shoot";
        if (action == "shoot" && point == null && follow == null) { point = lastAim; follow = lastTarget; }
        target = follow;
        aim = point ?? (aiming && target == null ? c.CursorWorldPosition : null);
        if (action == "move")
        {
            movement = Enum.Parse<InputType>(a.Text("direction"), ignoreCase: true);
            run = a.Flag("run");
            crouch = a.Flag("crouch");
        }
        if (action == "use")
        {
            use = Enum.Parse<InputType>(a.Text("mode", "use"), ignoreCase: true);
            // Native Item.Use gates tools such as a welding tool on Aim; Select needs Aim released.
            aiming = use == InputType.Use && follow != null && c.Inventory != null &&
                c.HeldItems.Any(i => i.RequireAimToUse && !i.IsShootable);
            hit = true;
        }
        actor = c;
#if SERVER
        c.Enabled = true;
#endif
        if (c != Character.Controlled && c.AIController is { Enabled: true } ai)
        {
            suspendedAi = ai;
            ai.Enabled = false;
        }
        session = GameMain.GameSession;
        shooting = action == "shoot";
        shotsLeft = shots;
        expires = Environment.TickCount64 + duration;
        return new { characterId = c.ID, action, duration_ms = duration, shots };
    }

#if SERVER
    // Headless servers with no connected players disable non-bot characters by distance in Character.UpdateAll.
    internal static void KeepActorEnabled(Character __instance, ref bool value)
    {
        if (!value && Plugin.Active?.Input.actor == __instance) value = true;
    }
#endif

    internal static void BeforeControl(Character __instance)
    {
        var input = Plugin.Active?.Input;
        if (input?.actor != __instance) return;
        input.Check();
        if (!input.Active) return;
        if (input.movement.HasValue && __instance is AICharacter && !__instance.IsPlayer)
        {
            // Native Control skips GetTargetMovement for AICharacter, even with its AI paused.
            __instance.AnimController.TargetMovement = __instance.GetTargetMovement();
            if (__instance.SelectedItem?.GetComponent<Controller>() is not { ControlCharacterPose: true })
            {
                input.previousIgnorePlatforms ??= __instance.AnimController.IgnorePlatforms;
                __instance.AnimController.IgnorePlatforms = __instance.AnimController.TargetMovement.Y < -0.1f || __instance.IsClimbing;
            }
        }
        if ((input.target?.WorldPosition ?? input.aim) is not { } world) return;
        if (__instance.CursorPosition != input.writtenCursor) input.originalCursor = __instance.CursorPosition;
        __instance.CursorPosition = world - (__instance.Submarine?.Position ?? Vector2.Zero);
        if (__instance != Character.Controlled && __instance.IsHumanoid)
            __instance.AnimController.TargetDir = world.X >= __instance.WorldPosition.X ? Direction.Right : Direction.Left;
        input.writtenCursor = __instance.CursorPosition;
        if (!input.use.HasValue) return;
        if (!input.focused)
        {
            input.previousItem = __instance.FocusedItem;
            input.previousCharacter = __instance.FocusedCharacter;
            input.focused = true;
        }
        __instance.FocusedItem = input.target is Item item && __instance.CanInteractWith(item) ? item : null;
        __instance.FocusedCharacter = input.target is Character c && __instance.CanInteractWith(c) ? c : null;
    }

    internal static void BeforeInteraction(Character __instance, ref Vector2 mouseSimPos)
    {
        if (Plugin.Active?.Input is not { target: not null, use: not null } input || input.actor != __instance) return;
        BeforeControl(__instance);
        mouseSimPos = FarseerPhysics.ConvertUnits.ToSimUnits(__instance.CursorPosition);
    }

    internal static void AfterControl(Character __instance, float deltaTime)
    {
        if (Plugin.Active?.Input is { hit: true } input && input.actor == __instance && !__instance.IsPlayer)
            __instance.DoInteractionUpdate(deltaTime, FarseerPhysics.ConvertUnits.ToSimUnits(__instance.CursorPosition));
    }

    // All native readers (including network packing and Item.TryInteract) see the same fixed-step edge.
    internal static void EndActorUpdate(Character __instance)
    {
        if (Plugin.Active?.Input is { } input && input.actor == __instance) input.hit = false;
    }

    internal static void KeyHit(Character __instance, InputType inputType, ref bool __result)
    {
        if (Plugin.Active?.Input is { hit: true } input && input.actor == __instance && input.use == inputType) __result = true;
    }

    internal static void KeyDown(Character __instance, InputType inputType, ref bool __result)
    {
        if (Plugin.Active?.Input is not { } input || input.actor != __instance) return;
        if (inputType == input.movement || inputType == InputType.Run && input.run || inputType == InputType.Crouch && input.crouch ||
            inputType == InputType.Use && input.use == inputType || inputType == InputType.Aim && input.aiming ||
            inputType == InputType.Shoot && input.shooting) __result = true;
    }

    internal static void BeforeFire(Projectile __instance, Character? character, out Character? __state) =>
        __state = character ?? __instance.User;

    internal static void Launched(bool __result, Character? __state)
    {
        var input = Plugin.Active?.Input;
        if (__result && input != null && input.actor == __state && input.shotsLeft > 0 && --input.shotsLeft == 0) input.Clear();
    }

    private void StopCounting()
    {
        if (countHooks == null) return;
        countHooks.Unpatch(Telemetry.Fire, AccessTools.Method(typeof(TestInput), nameof(Launched)));
        countHooks.Unpatch(Telemetry.Fire, AccessTools.Method(typeof(TestInput), nameof(BeforeFire)));
        countHooks = null;
    }

    internal void Stop() { Clear(); StopCounting(); }

    private void Clear()
    {
        if (actor is { Removed: false } && originalCursor.HasValue && actor.CursorPosition == writtenCursor)
            actor.CursorPosition = originalCursor.Value;
        if (actor is { Removed: false })
        {
            if (focused)
            {
                if (actor.FocusedItem == target as Item) actor.FocusedItem = previousItem is { Removed: false } ? previousItem : null;
                if (actor.FocusedCharacter == target as Character) actor.FocusedCharacter = previousCharacter is { Removed: false } ? previousCharacter : null;
            }
            if (movement.HasValue && actor is AICharacter && !actor.IsPlayer) actor.AnimController.TargetMovement = Vector2.Zero;
            if (previousIgnorePlatforms.HasValue) actor.AnimController.IgnorePlatforms = previousIgnorePlatforms.Value;
        }
        previousIgnorePlatforms = null;
        previousItem = null;
        previousCharacter = null;
        focused = run = crouch = hit = aiming = false;
        movement = use = null;
        if (suspendedAi != null) suspendedAi.Enabled = true;
        suspendedAi = null;
        actor = null;
        session = null;
        target = null;
        aim = originalCursor = writtenCursor = null;
        shooting = false;
        shotsLeft = 0;
    }
}
