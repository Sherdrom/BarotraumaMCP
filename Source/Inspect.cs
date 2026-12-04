using System.Reflection;
using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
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
        return Harmony.GetAllPatchedMethods().Select(m =>
        {
            var p = Harmony.GetPatchInfo(m);
            static string[] Owners(IEnumerable<Patch> patches) => patches.Select(x => x.owner).Distinct().ToArray();
            return new { method = $"{m.DeclaringType?.FullName}.{m}", prefix = Owners(p.Prefixes), postfix = Owners(p.Postfixes),
                transpiler = Owners(p.Transpilers), finalizer = Owners(p.Finalizers) };
        }).Where(p => Matches(p.method, q) || p.prefix.Concat(p.postfix).Concat(p.transpiler).Concat(p.finalizer).Any(id => Matches(id, q)))
          .Take(limit).ToArray();
    }

    internal static object Prefabs(JsonElement a)
    {
        string q = a.Text("identifier");
        IEnumerable<Prefab> prefabs = a.Text("category") switch
        {
            "item" => ItemPrefab.Prefabs, "character" => CharacterPrefab.Prefabs,
            "affliction" => AfflictionPrefab.Prefabs, "talent" => TalentPrefab.TalentPrefabs,
            _ => throw new ArgumentException("Unknown prefab category.")
        };
        return prefabs.Select(p => (p, name: p switch
        {
            ItemPrefab i => i.Name.Value, CharacterPrefab c => c.Name, AfflictionPrefab f => f.Name.Value,
            TalentPrefab t => t.DisplayName.Value, _ => p.Identifier.Value
        })).Where(x => Matches(x.p.Identifier.Value, q) || Matches(x.name, q))
          .OrderByDescending(x => x.p.Identifier.Value.Equals(q, StringComparison.OrdinalIgnoreCase))
          .Take(a.Int("limit", 10, 1, 50)).Select(x => new { identifier = x.p.Identifier.Value, x.name, package = x.p.ContentPackage?.Name,
              path = x.p.FilePath.Value, summary = (object?)(x.p switch
              {
                  ItemPrefab i => (object)new { maxStackSize = i.MaxStackSize, category = i.Category.ToString() },
                  CharacterPrefab c => new { group = c.Group.Value }, AfflictionPrefab f => new { maxStrength = f.MaxStrength },
                  TalentPrefab t => new { description = Arguments.Short(t.Description?.Value, 512) }, _ => null
              }) }).ToArray();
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
        return entities.Take(a.Int("limit", 5, 1, 20)).Select(e => new { id = e.ID, type = e.GetType().Name,
            identifier = Identifier(e), name = Name(e), position = XY(e.WorldPosition),
            details = e switch
            {
                Item i => (object)new { condition = i.Condition, quality = i.Quality, container = i.ParentInventory?.Owner?.ID,
                    components = i.Components.Select(Component).ToArray() },
                Character c => new { team = c.TeamID.ToString(), health = c.Vitality, dead = c.IsDead, hull = c.CurrentHull?.ID },
                Hull room => new { water = room.WaterPercentage, oxygen = room.OxygenPercentage }, _ => null
            } }).ToArray();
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
        return new { entityId = item.ID, component, field, oldValue = before, newValue = Scalar(Get(m, c)) };

        static float Finite(JsonElement element) => float.IsFinite(element.GetSingle()) ? element.GetSingle() : throw new ArgumentException("Expected finite number.");
    }

    internal static object UI(JsonElement a)
    {
        string q = a.Text("query", "");
        int depth = a.Int("max_depth", 6, 0, 24), limit = a.Int("max_nodes", 120, 1, 500);
        bool visibleOnly = a.Flag("only_visible", true);
        var nodes = new List<object>();
        var seen = new HashSet<GUIComponent>();
        bool truncated = false;
        void Visit(GUIComponent? c, int level, string? parent, bool inheritedVisible)
        {
            if (c == null || level > depth || !seen.Add(c)) return;
            bool visible = inheritedVisible && c.Visible;
            if (visibleOnly && !visible) return;
            if (nodes.Count >= limit || seen.Count > 8192) { truncated = true; return; }
            string type = c.GetType().Name;
            string text = c switch
            {
                GUITextBox box => box.Censor ? "•••" : box.Text,
                GUITextBlock b => b.Censor ? "•••" : b.Text?.SanitizedValue ?? "", GUIButton b => b.Text?.Value ?? "", _ => ""
            };
            var rect = c.Rect;
            string path = parent == null ? type : parent + "/" + type;
            if (Matches(type, q) || Matches(text, q))
                nodes.Add(new { type, path, depth = level, rect = new { x = rect.X, y = rect.Y, w = rect.Width, h = rect.Height },
                    text = Arguments.Short(text, 160), visible, children = c.CountChildren,
                    overflowsParent = c.Parent is { } p && !p.Rect.Contains(rect) });
            if (level >= depth) return;
            foreach (var child in c.Children) { Visit(child, level + 1, path, visible); if (truncated) break; }
        }
        foreach (var box in GUIMessageBox.MessageBoxes.AsEnumerable().Reverse()) Visit(box, 0, null, true);
        Visit(Screen.Selected?.Frame, 0, null, true);
        if (GameMain.Instance != null)
        {
            // HUD overlays can have roots independent of the selected screen frame.
            var current = (List<GUIComponent>)typeof(GUI).GetField("updateList", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var active = current.ToHashSet();
            foreach (var c in current.Where(c => c.Parent == null || !active.Contains(c.Parent))) Visit(c, 0, null, true);
        }
        return new { nodes = nodes.ToArray(), truncated };
    }
}
