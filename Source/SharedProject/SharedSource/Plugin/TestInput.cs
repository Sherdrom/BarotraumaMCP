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
    private bool shooting;
    private int shotsLeft;
    private Harmony? countHooks;

    internal bool Active => actor != null;
    internal void Check()
    {
        if (actor != null && (Environment.TickCount64 >= expires || !Simulation.InRoundScreen || session != GameMain.GameSession ||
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
        if (action == "select_slot")
        {
            var inventory = c.Inventory ?? throw new ApiError(409, "Character has no inventory.");
            int slot = a.GetProperty("slot").GetInt32();
            int index = slot switch
            {
                10 => inventory.FindLimbSlot(InvSlotType.RightHand),
                11 => inventory.FindLimbSlot(InvSlotType.LeftHand),
#if CLIENT
                _ when inventory.visualSlots != null => Array.FindIndex(inventory.visualSlots, s => s?.InventoryKeyIndex == slot),
#endif
                _ => Enumerable.Range(0, inventory.Capacity).Where(i => inventory.SlotTypes[i] == InvSlotType.Any).Skip(slot).DefaultIfEmpty(-1).First()
            };
            if (index < 0 || inventory.GetItemAt(index) is not { } item)
                throw new ApiError(409, "Quick or hand slot is empty or unavailable.");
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
        if (action is not ("aim" or "shoot")) throw new ArgumentException("Unknown input action.");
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
        int duration = a.Int("duration_ms", action == "shoot" && shots == 0 ? 300 : 5000, 16, 5000);
        if (shots > 0 && a.TryGetProperty("duration_ms", out _)) throw new ArgumentException("Choose shots or duration_ms.");
        Check();
        if (shots > 0 && countHooks == null)
        {
            harmony.Patch(Telemetry.Fire, prefix: new HarmonyMethod(typeof(TestInput), nameof(BeforeFire)),
                postfix: new HarmonyMethod(typeof(TestInput), nameof(Launched)));
            countHooks = harmony;
        }
        if (actor != c) Clear();
        if (point != null || follow != null || actor == null)
        {
            target = follow;
            aim = point ?? (follow == null ? c.CursorWorldPosition : null);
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
        if (__instance.CursorPosition != input.writtenCursor) input.originalCursor = __instance.CursorPosition;
        var world = input.target?.WorldPosition ?? input.aim!.Value;
        __instance.CursorPosition = world - (__instance.Submarine?.Position ?? Vector2.Zero);
        if (__instance != Character.Controlled && __instance.IsHumanoid)
            __instance.AnimController.TargetDir = world.X >= __instance.WorldPosition.X ? Direction.Right : Direction.Left;
        input.writtenCursor = __instance.CursorPosition;
    }

    // Override only the read. No Key, physical button or queued hit needs releasing.
    internal static void KeyDown(Character __instance, InputType inputType, ref bool __result)
    {
        var input = Plugin.Active?.Input;
        if (input?.actor == __instance && (inputType == InputType.Aim || inputType == InputType.Shoot && input.shooting))
            __result = true;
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
