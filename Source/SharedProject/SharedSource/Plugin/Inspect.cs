using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace BarotraumaMCP;

internal static class Inspect
{
    private static bool Matches(string? s, string query) => s?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
    internal static object XY(Vector2 v) => new { x = v.X, y = v.Y };

    internal static object Patches(JsonElement a)
    {
        string q = a.Text("query", "");
        int limit = a.Int("limit", 50, 1, 200);
        bool conflicts = a.Flag("conflicts_only");
        return Harmony.GetAllPatchedMethods().Select(m => (method: m, info: Harmony.GetPatchInfo(m)))
            .Where(x => !conflicts || x.info.Owners.Distinct().Skip(1).Any()).Select(x =>
        {
            var (m, p) = x;
            static object[] Details(string kind, IEnumerable<Patch> patches) => patches.Select(v => (object)new
                { kind, v.owner, v.priority, v.before, v.after }).ToArray();
            static string[] Owners(IEnumerable<Patch> patches) => patches.Select(x => x.owner).Distinct().ToArray();
            return new { method = $"{m.DeclaringType?.FullName}.{m}", prefix = Owners(p.Prefixes), postfix = Owners(p.Postfixes),
                transpiler = Owners(p.Transpilers), finalizer = Owners(p.Finalizers),
                patches = Details("prefix", p.Prefixes).Concat(Details("postfix", p.Postfixes)).Concat(Details("transpiler", p.Transpilers)).Concat(Details("finalizer", p.Finalizers)).ToArray() };
        }).Where(p => Matches(p.method, q) || p.prefix.Concat(p.postfix).Concat(p.transpiler).Concat(p.finalizer).Any(id => Matches(id, q)))
          .Take(limit).ToArray();
    }

    internal static object Prefabs(JsonElement a)
    {
        string q = a.Text("identifier");
        int limit = a.Int("limit", 10, 1, 50);
        bool xml = a.Flag("include_xml");
        return a.Text("category") switch
        {
            "item" => Read(ItemPrefab.Prefabs), "character" => Read(CharacterPrefab.Prefabs),
            "affliction" => Read(AfflictionPrefab.Prefabs), "talent" => Read(TalentPrefab.TalentPrefabs),
            "structure" => Read(StructurePrefab.Prefabs), "job" => Read(JobPrefab.Prefabs), "event" => Read(EventPrefab.Prefabs),
            "submarine" => SubmarineInfo.SavedSubmarines.Where(s => Matches(s.Name, q) || Matches(s.DisplayName?.Value, q))
                .OrderByDescending(s => s.Name.Equals(q, StringComparison.OrdinalIgnoreCase)).Take(limit)
                .Select(s => Row(s.Name, s.DisplayName?.Value ?? s.Name, s.FindPackage()?.Name, s.FilePath,
                    new { type = s.Type.ToString(), price = s.Price }, [], null)).ToArray(),
            _ => throw new ArgumentException("Unknown prefab category.")
        };

        object[] Read<T>(PrefabCollection<T> collection) where T : Prefab
        {
            var hits = collection.Select(p => (p, name: p switch
            {
                ItemPrefab i => i.Name.Value, CharacterPrefab c => c.Name, AfflictionPrefab f => f.Name.Value,
                TalentPrefab t => t.DisplayName.Value, StructurePrefab s => s.Name.Value, JobPrefab j => j.Name.Value,
                EventPrefab e => e.Name?.Value ?? e.Identifier.Value, _ => p.Identifier.Value
            })).Where(x => Matches(x.p.Identifier.Value, q) || Matches(x.name, q))
              .OrderByDescending(x => x.p.Identifier.Value.Equals(q, StringComparison.OrdinalIgnoreCase)).Take(limit).ToArray();
            var ids = hits.Select(x => x.p.Identifier).ToHashSet();
            var chains = collection.AllPrefabs.Where(kv => ids.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            return hits.Select(x =>
            {
                var selector = chains[x.p.Identifier];
                var chain = selector.OrderBy(p => p == selector.BasePrefab)
                    .Select(p => new { package = p.ContentPackage?.Name, path = p.FilePath.Value }).ToArray();
                object? summary = x.p switch
                {
                    ItemPrefab i => new { maxStackSize = i.MaxStackSize, category = i.Category.ToString() },
                    CharacterPrefab c => new { group = c.Group.Value }, AfflictionPrefab f => new { maxStrength = f.MaxStrength },
                    TalentPrefab t => new { description = Arguments.Short(t.Description?.Value, 512) },
                    StructurePrefab s => new { health = s.Health }, JobPrefab j => new { maxNumber = j.MaxNumber },
                    EventPrefab e => new { type = e.EventType?.Name }, _ => null
                };
                ContentXElement? element = !xml ? null : x.p switch
                {
                    // ConfigElement contains inherited XML for variants. Keep the active declaration itself.
                    ItemPrefab or CharacterPrefab => (ContentXElement?)AccessTools.Field(x.p.GetType(), "originalElement").GetValue(x.p),
                    TalentPrefab t => t.ConfigElement,
                    StructurePrefab s => s.ConfigElement, JobPrefab j => j.Element, EventPrefab e => e.ConfigElement,
                    AfflictionPrefab f => (ContentXElement?)AccessTools.Field(typeof(AfflictionPrefab), "configElement").GetValue(f),
                    _ => null
                };
                return Row(x.p.Identifier.Value, x.name, x.p.ContentPackage?.Name, x.p.FilePath.Value, summary,
                    chain.Length > 1 ? chain : [], element);
            }).ToArray();
        }

        object Row(string identifier, string name, string? package, string path, object? summary, object[] overrides, ContentXElement? element)
        {
            var row = new Dictionary<string, object?> { ["identifier"] = identifier, ["name"] = name, ["package"] = package,
                ["path"] = path, ["summary"] = summary, ["overrides"] = overrides };
            if (xml)
            {
                string? source = element?.Element.ToString(SaveOptions.DisableFormatting);
                row["xml"] = source?.Length > 4000 ? source[..(char.IsHighSurrogate(source[3999]) ? 3999 : 4000)] : source;
                row["xmlTruncated"] = source?.Length > 4000;
            }
            return row;
        }
    }

    internal static object Entities(JsonElement a)
    {
        IEnumerable<Entity> entities;
        if (a.TryGetProperty("id", out _))
        {
            var entity = Entity.FindEntityByID((ushort)a.Int("id", 0, 0, 65535));
            if (entity is not (Item or Character or Hull) || entity.Removed) throw new ApiError(404, "Entity not found.");
            entities = [entity];
        }
        else
        {
            string q = a.Text("query");
            entities = Item.ItemList.Cast<Entity>().Concat(Character.CharacterList).Concat(Hull.HullList)
                .Where(e => !e.Removed && (Matches(Name(e), q) || Matches(Identifier(e), q) || (e is Hull h && Matches(h.RoomName, q))));
        }
        bool full = a.Text("detail", "summary") == "full";
        return entities.Take(a.Int("limit", 5, 1, 20)).Select(e => new { id = e.ID, type = e.GetType().Name,
            identifier = Identifier(e), name = Name(e), position = XY(e.WorldPosition), details = Details(e, full) }).ToArray();
    }

    internal static int OpenGaps(Hull h) => h.ConnectedGaps.Count(g => g.Open > 0 && !g.Removed);

    private static object Details(Entity e, bool full)
    {
        var details = new Dictionary<string, object?>();
        switch (e)
        {
            case Hull h:
                details["water"] = h.WaterPercentage;
                details["oxygen"] = h.OxygenPercentage;
                if (!full) break;
                details["fireCount"] = h.FireCount;
                details["fires"] = h.FireSources.Take(16).Select(f => new { position = XY(f.WorldPosition), size = XY(f.Size) }).ToArray();
                details["gapCount"] = h.ConnectedGaps.Count;
                details["openGaps"] = OpenGaps(h);
                details["lethalPressure"] = h.LethalPressure;
                break;
            case Item i:
                details["condition"] = i.Condition;
                details["quality"] = i.Quality;
                details["container"] = i.ParentInventory?.Owner?.ID;
                details["components"] = i.Components.Select(Component).ToArray();
                if (full && i.GetComponent<ConnectionPanel>() is { } panel)
                    details["connections"] = panel.Connections.Take(64).Select(c => new
                    {
                        name = c.Name, isOutput = c.IsOutput,
                        recipients = c.Recipients.Take(64).Select(r => new { itemId = r.Item.ID, itemName = r.Item.Name, connection = r.Name }).ToArray(),
                        lastSignal = (c.IsOutput ? c.LastSentSignal : c.LastReceivedSignal).value is { } signal ? Arguments.Short(signal, 256) : null
                    }).ToArray();
                break;
            case Character c:
                details["team"] = c.TeamID.ToString();
                details["health"] = c.Vitality;
                details["dead"] = c.IsDead;
                details["hull"] = c.CurrentHull?.ID;
                if (!full) break;
                details["vitality"] = c.Vitality;
                details["maxVitality"] = c.CharacterHealth.MaxVitality;
                details["oxygen"] = c.Oxygen;
                details["bloodloss"] = c.Bloodloss;
                details["stun"] = c.Stun;
                details["unconscious"] = c.IsUnconscious;
                details["afflictions"] = c.CharacterHealth.GetAllAfflictions().Where(f => f.Strength > 0).OrderByDescending(f => f.Strength)
                    .Select(f => new { identifier = f.Prefab.Identifier.Value, strength = f.Strength, maxStrength = f.Prefab.MaxStrength }).ToArray();
                details["heldItems"] = c.HeldItems.Select(i => new { id = i.ID, identifier = Identifier(i), name = i.Name }).ToArray();
                details["inventory"] = c.Inventory is { } inv ? Enumerable.Range(0, inv.Capacity).SelectMany(slot => inv.GetItemsAt(slot)
                    .Select(i => new { slot, slotType = inv.SlotTypes[slot].ToString(), id = i.ID, identifier = Identifier(i), name = i.Name, condition = i.Condition })).Take(64).ToArray() : [];
                if (c.AIController is { } ai)
                    details["ai"] = new { enabled = ai.Enabled, type = ai.GetType().Name, objective = ai switch
                    {
                        HumanAIController human => human.ObjectiveManager?.CurrentObjective?.Identifier.Value,
                        EnemyAIController enemy => enemy.State.ToString(), _ => null
                    } };
                break;
        }
        return details;
    }

    internal static object Snapshots(JsonElement a)
    {
        IEnumerable<Entity> entities = Catalog.EntityIds(a) is { } ids
            ? ids.Distinct().Select(Entity.FindEntityByID).Where(e => e is Item or Character or Hull)
            : a.Text("scope", "all") switch
            {
                "characters" => Character.CharacterList,
                "items" => Item.ItemList,
                "hulls" => Hull.HullList,
                "all" => Item.ItemList.Cast<Entity>().Concat(Character.CharacterList).Concat(Hull.HullList),
                _ => throw new ArgumentException("Invalid scope.")
            };
        return entities.Where(e => !e.Removed).Select(e =>
        {
            var snapshot = new Dictionary<string, object?> { ["id"] = e.ID, ["type"] = e.GetType().Name,
                ["identifier"] = Identifier(e), ["position"] = XY(e.WorldPosition) };
            switch (e)
            {
                case Item i:
                    snapshot["condition"] = i.Condition;
                    snapshot["quality"] = i.Quality;
                    snapshot["container"] = i.ParentInventory?.Owner?.ID;
                    snapshot["contained"] = i.Components.OfType<ItemContainer>().SelectMany(c => c.Inventory.AllItems)
                        .Select(item => item.ID).Distinct().Order().ToArray();
                    snapshot["components"] = i.Components.Select(c => c switch
                    {
                        Door door => (object)new { type = "Door", open = door.IsOpen },
                        Pump pump => new { type = "Pump", on = pump.IsOn, flow = pump.FlowPercentage },
                        Engine engine => new { type = "Engine", force = engine.Force },
                        LightComponent light => new { type = "LightComponent", on = light.IsOn },
                        PowerContainer battery => new { type = "PowerContainer", charge = battery.Charge, rechargeSpeed = battery.RechargeSpeed },
                        Reactor reactor => new { type = "Reactor", fissionRate = reactor.FissionRate, turbineOutput = reactor.TurbineOutput },
                        ItemContainer container => new { type = "ItemContainer", autoFill = container.AutoFill },
                        _ => null
                    }).Where(c => c != null).ToArray();
                    break;
                case Character c:
                    snapshot["team"] = c.TeamID.ToString();
                    snapshot["health"] = c.Vitality;
                    snapshot["dead"] = c.IsDead;
                    snapshot["unconscious"] = c.IsUnconscious;
                    snapshot["hull"] = c.CurrentHull?.ID;
                    snapshot["heldItems"] = c.HeldItems.Select(i => i.ID).Distinct().Order().ToArray();
                    snapshot["afflictions"] = c.CharacterHealth.GetAllAfflictions().Where(f => f.Strength > 0)
                        .GroupBy(f => f.Prefab.Identifier.Value).ToDictionary(g => g.Key, g => g.Sum(f => f.Strength));
                    break;
                case Hull h:
                    snapshot["water"] = h.WaterPercentage;
                    snapshot["oxygen"] = h.OxygenPercentage;
                    break;
            }
            return snapshot;
        }).ToArray();
    }

    private static string Name(Entity e) => e switch { Item i => i.Name, Character c => c.Name, Hull h => h.DisplayName?.Value ?? h.RoomName, _ => "" };

    private static string Identifier(Entity entity) => entity switch
        { Item i => i.Prefab.Identifier.Value, Character c => c.SpeciesName.Value, Hull => "hull", _ => "" };

    private const BindingFlags PublicInstance = BindingFlags.Public | BindingFlags.Instance;
    private static Type? ScalarType(MemberInfo m)
    {
        var t = m switch { FieldInfo f => f.FieldType, PropertyInfo p when p.GetMethod?.IsPublic == true &&
            p.GetIndexParameters().Length == 0 => p.PropertyType, _ => null };
        return t == typeof(bool) || t == typeof(int) || t == typeof(float) || t == typeof(string) || t == typeof(Vector2) ? t : null;
    }
    private static object? Get(MemberInfo m, ItemComponent c) => m is FieldInfo f ? f.GetValue(c) : ((PropertyInfo)m).GetValue(c);
    private static object? Scalar(object? value) => value switch
    {
        Vector2 v when float.IsFinite(v.X) && float.IsFinite(v.Y) => XY(v), Vector2 v => v.ToString(),
        float f when !float.IsFinite(f) => f.ToString(), string s => Arguments.Short(s, 256), _ => value
    };

    private static object Component(ItemComponent c)
    {
        var fields = new Dictionary<string, object?>();
        foreach (var member in c.GetType().GetMembers(PublicInstance).Where(m => ScalarType(m) != null).Take(48))
        {
            try { fields.TryAdd(member.Name, Scalar(Get(member, c))); }
            catch (TargetInvocationException) { /* Some getters require an initialized physics body. */ }
        }
        return new { type = c.GetType().Name, fields,
            contained = (c as ItemContainer)?.Inventory.AllItems.Take(64).Select(i => i.ID).ToArray() };
    }

    internal static object SetField(JsonElement a)
    {
        var item = Entity.FindEntityByID((ushort)a.GetProperty("entityId").GetUInt16()) as Item ?? throw new ApiError(404, "Item not found.");
        string component = a.Text("component"), field = a.Text("field");
        var c = item.Components.SingleOrDefault(c => c.GetType().Name.Equals(component, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiError(404, "Component not found.");
        var m = c.GetType().GetMember(field, PublicInstance | BindingFlags.IgnoreCase).SingleOrDefault();
        if (m == null || ScalarType(m) is not { } t || m is FieldInfo { IsInitOnly: true } ||
            m is PropertyInfo p && p.SetMethod?.IsPublic != true) throw new ArgumentException("Expected a writable public scalar or Vector2 member.");
        var v = a.GetProperty("value");
        object? value;
        if (t == typeof(Vector2)) value = new Vector2(Finite(v.GetProperty("x")), Finite(v.GetProperty("y")));
        else if (t == typeof(float)) value = Finite(v);
        else if (t == typeof(int)) value = v.GetInt32();
        else if (t == typeof(bool)) value = v.GetBoolean();
        else value = v.GetString() ?? throw new ArgumentException("Expected a string.");
        var before = Scalar(Get(m, c));
        if (m is FieldInfo f) f.SetValue(c, value); else ((PropertyInfo)m).SetValue(c, value);
#if SERVER
        var editable = item.GetProperties<Editable>().FirstOrDefault(p => p.obj == c && p.property.Name.Equals(m.Name, StringComparison.OrdinalIgnoreCase));
        if (editable.property != null) PluginServiceProvider.GetService<IGameNetwork>().CreateVanillaEntityEvent(item,
            new Item.ChangePropertyEventData(editable.property, c));
#endif
        return new { entityId = item.ID, component, field, oldValue = before, newValue = Scalar(Get(m, c)) };

        static float Finite(JsonElement element) => float.IsFinite(element.GetSingle()) ? element.GetSingle() : throw new ArgumentException("Expected finite number.");
    }

}
