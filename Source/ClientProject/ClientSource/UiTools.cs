using System.Text.Json;
using Barotrauma;
using HarmonyLib;

namespace BarotraumaMCP;

internal sealed class UiTools
{
    private enum Surface { Dialog, Screen, Hud }
    private sealed record Node(WeakReference<GUIComponent> Control, WeakReference<GUIComponent> Root, Surface Surface);
    private readonly Dictionary<int, Node> nodes = new();
    private int next;
    internal void Clear() => nodes.Clear();
    private int Remember(GUIComponent c, (GUIComponent root, Surface surface) owner)
    {
        int id = checked(++next);
        nodes.Add(id, new(new(c), new(owner.root), owner.surface));
        return id;
    }

    private static IEnumerable<(GUIComponent root, Surface surface)> Roots()
    {
        foreach (var box in GUIMessageBox.MessageBoxes.AsEnumerable().Reverse()) yield return (box, Surface.Dialog);
        if (Screen.Selected?.Frame is { } frame) yield return (frame, Surface.Screen);
        if (GameMain.Instance == null) yield break;
        var list = (List<GUIComponent>)AccessTools.Field(typeof(GUI), "updateList").GetValue(null)!;
        var active = list.ToHashSet();
        foreach (var c in list)
            if (c.Parent == null || !active.Contains(c.Parent)) yield return (c, Surface.Hud);
    }

    private static string Label(GUIComponent c) => c switch
    {
        GUITextBox box => box.Censor ? "•••" : box.Text,
        GUITextBlock b => b.Censor ? "•••" : b.Text?.SanitizedValue ?? "",
        GUIButton b => b.TextBlock?.Text?.SanitizedValue ?? "",
        GUITickBox t => t.Text?.Value ?? "",
        _ => ""
    };

    private static bool IsInteractable(GUIComponent c)
    {
        if (!c.Enabled || !c.CanBeFocused) return false;
        if (GameMain.Instance != null && !UpdateSet.Contains(c)) return false;
        // Non-interactive layout groups can have Enabled=false and still update their children.
        for (GUIComponent? p = c; p != null; p = p.Parent) if (!p.Visible) return false;
        return true;
    }

    private static bool CanClick(GUIComponent c) =>
        c is (GUITickBox or GUIButton { CanBeSelected: true, RequireHold: false }) && IsInteractable(c);

    private static bool CanEdit(GUIComponent c) => c is GUITextBox { Readonly: false } && IsInteractable(c);

    private static readonly HashSet<GUIComponent> UpdateSet = (HashSet<GUIComponent>)AccessTools.Field(typeof(GUI), "updateListSet").GetValue(null)!;

    internal object Inspect(JsonElement a) => Snapshot(a, TargetFilter.None);

    private enum TargetFilter { None, Clickable, Editable }
    private sealed record Tree(object[] nodes, bool truncated);
    private Tree Snapshot(JsonElement a, TargetFilter filter)
    {
        Clear();
        bool filtered = filter != TargetFilter.None;
        string query = a.Text("query", "");
        int depth = filtered ? 128 : a.Int("max_depth", 6, 0, 24);
        int limit = filtered ? 512 : a.Int("max_nodes", 120, 1, 500);
        bool visibleOnly = a.Flag("only_visible", true);
        var result = new List<object>();
        var seen = new HashSet<GUIComponent>();
        bool truncated = false;
        void Visit(GUIComponent c, int level, string? parent, bool visible, (GUIComponent root, Surface surface) owner)
        {
            if (!seen.Add(c)) return;
            visible &= c.Visible;
            if (visibleOnly && !visible) return;
            if (result.Count >= limit || seen.Count > 8192) { truncated = true; return; }
            string type = c.GetType().Name, text = Label(c);
            string path = parent == null ? type : parent + "/" + type;
            bool clickable = CanClick(c), editable = CanEdit(c);
            bool matchesFilter = filter switch { TargetFilter.Clickable => clickable, TargetFilter.Editable => editable, _ => true };
            if (matchesFilter && (type.Contains(query, StringComparison.OrdinalIgnoreCase) || text.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                var rect = c.Rect;
                result.Add(new { nodeId = Remember(c, owner), clickable, editable, type, path, depth = level,
                    rect = new { x = rect.X, y = rect.Y, w = rect.Width, h = rect.Height },
                    text = Arguments.Short(text, 160), visible, children = c.CountChildren,
                    overflowsParent = c.Parent is { } p && !p.Rect.Contains(rect) });
            }
            if (level >= depth) { if (filtered && c.CountChildren > 0) truncated = true; return; }
            foreach (var child in c.Children) { Visit(child, level + 1, path, visible, owner); if (truncated) break; }
        }
        foreach (var owner in Roots())
        {
            bool visible = true;
            for (var parent = owner.root.Parent; parent != null; parent = parent.Parent) visible &= parent.Visible;
            Visit(owner.root, 0, null, visible, owner);
            if (truncated) break;
        }
        return new(result.ToArray(), truncated);
    }

    private (int id, GUIComponent? control, object? ambiguous) Resolve(JsonElement a, TargetFilter filter)
    {
        bool byId = a.TryGetProperty("nodeId", out _);
        if (byId == a.TryGetProperty("query", out _)) throw new ArgumentException("Supply nodeId or query.");
        int id;
        if (byId) id = a.Int("nodeId", 0, 1, int.MaxValue);
        else
        {
            var tree = Snapshot(a, filter);
            if (tree.truncated || tree.nodes.Length > 1)
                return (0, null, new { handled = false, error = "Query is ambiguous or search limit reached.", candidates = tree.nodes, tree.truncated });
            if (nodes.Count == 0) throw new ApiError(404, filter == TargetFilter.Editable ? "No editable text box match." : "No clickable match.");
            id = nodes.Keys.Single();
        }
        if (!nodes.TryGetValue(id, out var node) || !node.Control.TryGetTarget(out var c) || !node.Root.TryGetTarget(out var root))
            throw new ApiError(404, "Stale UI node.");
        bool ready = filter == TargetFilter.Editable ? CanEdit(c) : CanClick(c);
        if (!ready || (root != c && !root.IsParentOf(c)) || !Roots().Contains((root, node.Surface)))
            throw new ApiError(409, filter == TargetFilter.Editable
                ? "Control is detached, hidden, disabled, readonly or not a text box."
                : "Control is detached, hidden, disabled or not clickable.");
        return (id, c, null);
    }

    internal object Click(JsonElement a)
    {
        var (id, c, ambiguous) = Resolve(a, TargetFilter.Clickable);
        if (ambiguous != null) return ambiguous;
        bool handled;
        if (c is GUIButton b)
        {
            if (b.OnClicked == null) { b.Selected = !b.Selected; handled = true; }
            else if ((handled = b.OnClicked(b, b.UserData))) b.State = GUIComponent.ComponentState.Selected;
        }
        else
        {
            bool old = c!.Selected;
            ((GUITickBox)c).SetSelected(!old);
            handled = c.Selected != old;
        }
        return new { nodeId = id, handled, selected = c.Selected, screen = Screen.Selected?.GetType().Name,
            dialogs = GUIMessageBox.MessageBoxes.Count, inRound = Plugin.InRound };
    }

    internal object SetText(JsonElement a)
    {
        var (id, c, ambiguous) = Resolve(a, TargetFilter.Editable);
        if (ambiguous != null) return ambiguous;
        var box = (GUITextBox)c!;
        string value = a.GetProperty("text").GetString() ?? throw new ArgumentException("Expected text.");
        box.Text = value;
        box.CaretIndex = box.Text.Length;
        bool submitted = false;
        if (a.Flag("submit"))
        {
            submitted = box.OnEnterPressed?.Invoke(box, box.Text) ?? false;
            if (box.DeselectAfterMessage && box.Selected) box.Deselect();
        }
        return new { nodeId = id, handled = true, submitted, text = Arguments.Short(Label(box), 160),
            censored = box.Censor, screen = Screen.Selected?.GetType().Name,
            dialogs = GUIMessageBox.MessageBoxes.Count, inRound = Plugin.InRound };
    }
}
