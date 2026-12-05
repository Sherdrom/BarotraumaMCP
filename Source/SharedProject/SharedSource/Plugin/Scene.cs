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

    internal static object HullState(JsonElement a)
    {
        Hull hull;
        if (a.TryGetProperty("hullId", out var id))
            hull = Entity.FindEntityByID(id.GetUInt16()) as Hull ?? throw new ApiError(404, "Hull not found.");
        else
        {
            var actor = a.TryGetProperty("characterId", out id)
                ? Entity.FindEntityByID(id.GetUInt16()) as Character ?? throw new ApiError(404, "Character not found.")
#if SERVER
                : throw new ApiError(409, "Supply hullId or characterId on the server.");
#else
                : Character.Controlled;
#endif
            hull = actor?.CurrentHull ?? throw new ApiError(409, "No character in a hull.");
        }
        string fire = a.Text("fire", "");
        FireSource? added = null;
        if (fire == "ignite")
        {
            var ignition = new Vector2(hull.WorldPosition.X, Math.Max(hull.WorldPosition.Y, hull.WorldSurface));
            if (hull.FireCount >= Hull.MaxFireSources || Hull.FindHull(ignition, hull) != hull)
                throw new ApiError(409, "No space for another fire in this hull.");
            added = new FireSource(ignition, hull);
            if (!hull.FireSources.Contains(added))
            {
                added.Remove();
                throw new ApiError(409, "The hull could not sustain a fire.");
            }
            added.Size = new Vector2(a.Number("fire_size", 50), added.Size.Y);
        }
        ushort? breachedWallId = null;
        if (a.Flag("breach"))
        {
            breachedWallId = Breach(hull);
            if (breachedWallId == null)
            {
                added?.Remove();
                throw new ApiError(409, "No destructible wall section connected to this hull.");
            }
        }
        if (fire == "extinguish") Extinguish(hull);
        if (a.TryGetProperty("water_percent", out var water)) hull.WaterVolume = hull.Volume * (water.GetSingle() / 100);
        if (a.TryGetProperty("oxygen_percent", out var oxygen)) hull.OxygenPercentage = oxygen.GetSingle();
#if SERVER
        if (!hull.IdFreed) hull.CreateStatusEvent();
#endif
        return new { hullId = hull.ID, name = hull.DisplayName?.Value ?? hull.RoomName, water = hull.WaterPercentage,
            oxygen = hull.OxygenPercentage, fireCount = hull.FireCount, openGaps = Inspect.OpenGaps(hull), breachedWallId };
    }

    private static void Extinguish(Hull hull)
    {
        foreach (var fire in hull.FireSources.ToArray()) fire.Remove();
    }

    private static ushort? Breach(Hull hull)
    {
        if (hull.Submarine is { GodMode: true }) return null;
        foreach (var wall in Structure.WallList.Where(w => w.Submarine == hull.Submarine && !w.IsDisabled &&
            w.HasBody && !w.IsPlatform && !w.Indestructible && w.MaxHealth > 0 && w.Prefab.MinHealth <= 0))
        {
            for (int i = 0; i < wall.SectionCount; i++)
            {
                var section = wall.Sections[i];
                if (section.NoPhysicsBody || (section.gap != null ? !hull.ConnectedGaps.Contains(section.gap)
                    : !GapTouches(wall, section.rect, hull))) continue;
                float previous = wall.SectionDamage(i);
                wall.SetDamage(i, wall.MaxHealth, createExplosionEffect: false);
                if (section.gap is { Open: > 0 } gap && hull.ConnectedGaps.Contains(gap)) return wall.ID;
                wall.SetDamage(i, previous, createExplosionEffect: false);
            }
        }
        return null;
    }

    private static bool GapTouches(Structure wall, Rectangle section, Hull hull)
    {
        // Match Structure.SetDamage's gap bounds and Gap.FindHulls' two sample points before damaging a wall.
        var rect = wall.Rect;
        bool horizontal = wall.IsHorizontal;
        int width = (int)(wall.BodyWidth * (horizontal ? section.Width / (float)rect.Width : 1));
        int height = (int)(wall.BodyHeight * (horizontal ? 1 : section.Height / (float)rect.Height));
        var offset = wall.BodyOffset * wall.Scale;
        int left = horizontal ? section.X : section.Center.X + (int)(-wall.BodyWidth / 2 + offset.X);
        int top = horizontal ? section.Y - section.Height / 2 + (int)(wall.BodyHeight / 2 + offset.Y) : section.Y;
        if (Math.Abs(wall.BodyRotation) > 0.01f)
        {
            float along = horizontal ? (section.Center.X - rect.Center.X) / (float)rect.Width * wall.BodyWidth
                : ((section.Y - section.Height / 2) - (rect.Y - rect.Height / 2)) / (float)rect.Height * wall.BodyHeight;
            if (horizontal ? wall.FlippedX : wall.FlippedY) along = -along;
            float angle = (horizontal ? 0 : MathHelper.PiOver2) - wall.BodyRotation;
            var pos = wall.Position + new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)) * along + offset;
            left = (int)(pos.X - width / 2);
            top = (int)(pos.Y + height / 2);
        }
        if (MathUtils.WrapAngleTwoPi(wall.RotationRad - MathHelper.PiOver4) % MathHelper.Pi < MathHelper.PiOver2)
        {
            left += width / 2 - height / 2;
            top += width / 2 - height / 2;
            (width, height) = (height, width);
            horizontal = !horizontal;
        }
        var first = horizontal ? new Vector2(left + width / 2, top + 11) : new Vector2(left - 11, top - height / 2);
        var second = horizontal ? new Vector2(first.X, top - height - 11) : new Vector2(left + width + 11, first.Y);
        return Submarine.RectContains(hull.Rect, first, true) || Submarine.RectContains(hull.Rect, second, true);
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
            foreach (var hull in Hull.HullList.Where(h => h.Submarine == sub))
            {
                if (hull.WaterVolume <= 0 && hull.FireCount == 0 && hull.OxygenPercentage == 100) continue;
                if (hull.WaterVolume > 0) { hull.WaterVolume = 0; hulls++; }
                Extinguish(hull);
                hull.OxygenPercentage = 100;
#if SERVER
                if (!hull.IdFreed) hull.CreateStatusEvent();
#endif
            }
        }
        foreach (var entity in entities) Entity.Spawner.AddEntityToRemoveQueue(entity);
        return new { queuedIds = entities.Select(e => e.ID).ToArray(), repairedSections = sections, repairedDevices = devices, drainedHulls = hulls };
    }
}
