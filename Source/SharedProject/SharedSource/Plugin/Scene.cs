using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace BarotraumaMCP;

internal static class Scene
{
    internal static object CharacterState(JsonElement a)
    {
        var actor = a.TryGetProperty("characterId", out var id)
            ? Entity.FindEntityByID(id.GetUInt16()) as Character ?? throw new ApiError(404, "Character not found.")
            : Character.Controlled ?? throw new ApiError(409, "Supply characterId when there is no controlled character.");
        var effects = a.TryGetProperty("afflictions", out var list) ? list.EnumerateArray().Select(entry =>
        {
            string name = entry.Text("identifier");
            var prefab = AfflictionPrefab.Prefabs.Find(p => p.Identifier == name) ?? throw new ApiError(404, "Unknown affliction: " + name);
            return prefab.Instantiate(entry.Number("strength", 0));
        }).ToArray() : [];
        if (a.Flag("heal_all"))
        {
            if (actor.IsDead) actor.Revive();
            actor.SetAllDamage(0, 0, 0);
            actor.Oxygen = 100;
            actor.Bloodloss = 0;
            actor.SetStun(0, true);
            actor.CharacterHealth.RemoveAllAfflictions();
        }
        foreach (var effect in effects) actor.CharacterHealth.ApplyAffliction(actor.AnimController.MainLimb, effect, allowStacking: false);
        if (a.TryGetProperty("teleport", out var point))
        {
            actor.TeleportTo(new Vector2(point.Number("x", 0), point.Number("y", 0)));
            actor.AnimController.Collider.ResetDynamics();
            foreach (var limb in actor.AnimController.Limbs)
                if (!limb.IsSevered) limb.body?.ResetDynamics();
        }
#if SERVER
        if (effects.Length > 0 || a.Flag("heal_all"))
            PluginServiceProvider.GetService<IGameNetwork>().CreateVanillaEntityEvent(actor,
                new Character.CharacterStatusEventData(forceAfflictionData: true, forceLimbSeveringData: false));
#endif
        return new { id = actor.ID, vitality = actor.Vitality, position = Inspect.XY(actor.WorldPosition), hull = actor.CurrentHull?.ID,
            afflictions = actor.CharacterHealth.GetAllAfflictions().Where(f => f.Strength > 0)
                .Select(f => new { identifier = f.Prefab.Identifier.Value, strength = f.Strength }).ToArray() };
    }

    internal static object Cleanup(JsonElement a)
    {
        var entities = new HashSet<Entity>();
        if (a.TryGetProperty("ids", out var ids))
            foreach (var id in ids.EnumerateArray())
                entities.Add(Entity.FindEntityByID(id.GetUInt16()) ?? throw new ApiError(404, "Unknown entity: " + id));
        if (a.Flag("remove_dead"))
            foreach (var c in Character.CharacterList.Where(c => c.IsDead && !c.IsPlayer)) entities.Add(c);
        int sections = 0, devices = 0, hulls = 0;
        if (a.Flag("repair_submarine"))
        {
            var sub = Submarine.MainSub ?? throw new ApiError(409, "No main submarine.");
            foreach (var wall in Structure.WallList.Where(w => w.Submarine == sub))
                for (int i = 0; i < wall.SectionCount; i++)
                    if (wall.SectionDamage(i) > 0) { wall.SetDamage(i, 0); sections++; }
            foreach (var item in Item.ItemList.Where(i => i.Submarine == sub && i.Condition < i.MaxCondition && i.GetComponent<Repairable>() != null))
            {
                item.Condition = item.MaxCondition;
                devices++;
            }
            foreach (var hull in Hull.HullList.Where(h => h.Submarine == sub && h.WaterVolume > 0))
            {
                hull.WaterVolume = 0;
                hulls++;
            }
        }
        foreach (var entity in entities) Entity.Spawner.AddEntityToRemoveQueue(entity);
        return new { queuedIds = entities.Select(e => e.ID).ToArray(), repairedSections = sections, repairedDevices = devices, drainedHulls = hulls };
    }
}
