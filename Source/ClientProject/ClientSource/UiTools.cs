using System.Text.Json;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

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
        GUIDropDown d => Label(d.Button),
        GUITickBox t => t.Text?.Value ?? "",
        _ => ""
    };

    private static bool Shown(GUIComponent c) => c.Visible && !(c.Parent is GUIDropDown { Dropped: false } d && d.ListBox == c);

    private static bool Visible(GUIComponent c)
    {
        for (GUIComponent? p = c; p != null; p = p.Parent) if (!Shown(p)) return false;
        return true;
    }

    private static readonly HashSet<GUIComponent> UpdateSet = (HashSet<GUIComponent>)AccessTools.Field(typeof(GUI), "updateListSet").GetValue(null)!;
    private static GUIListBox? ListOf(GUIComponent c) => c is GUIDropDown d ? d.ListBox : c as GUIListBox;
    private static GUIListBox? RowOwner(GUIComponent c) =>
        c.Parent?.Parent?.Parent is GUIListBox list && c.Parent == list.Content ? list : null;
    private static bool Selectable(GUIListBox list) => list.Enabled && list.CurrentSelectMode != GUIListBox.SelectMode.None &&
        (list.CanBeFocused || list.CanInteractWhenUnfocusable);

    private static IEnumerable<string> Actions(GUIComponent c)
    {
        if (!c.Enabled || !Visible(c) || GameMain.Instance != null && !UpdateSet.Contains(c)) yield break;
        if (!c.CanBeFocused && c is not GUIListBox { CanInteractWhenUnfocusable: true }) yield break;
        var owner = RowOwner(c);
        if (owner != null && !owner.Enabled) yield break;
        if (c is GUITickBox or GUIButton { CanBeSelected: true, RequireHold: false } || owner != null && Selectable(owner))
            yield return "click";
        if (c is GUITextBox { Readonly: false }) yield return "set_text";
        if (ListOf(c) is { } list && Selectable(list) && c is not GUIDropDown { ButtonEnabled: false }) yield return "select";
        if (c is GUIScrollBar or GUIListBox { ScrollBarEnabled: true, ScrollBar.Enabled: true }) yield return "scroll";
    }

    private static string OptionLabel(GUIComponent row)
    {
        string label = Label(row);
        if (label.Length == 0 && row.GetChild<GUITextBlock>() is { } text) label = Label(text);
        return label.Length == 0 && row.UserData is string data ? data : label;
    }

    internal object Inspect(JsonElement a) => Snapshot(a, null);

    private sealed record Tree(object[] nodes, bool truncated);
    private Tree Snapshot(JsonElement a, string? action)
    {
        Clear();
        bool filtered = action != null;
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
            visible &= Shown(c);
            if (visibleOnly && !visible) return;
            if (result.Count >= limit || seen.Count > 8192) { truncated = true; return; }
            string type = c.GetType().Name, text = RowOwner(c) == null ? Label(c) : OptionLabel(c);
            string path = parent == null ? type : parent + "/" + type;
            var actions = Actions(c).ToArray();
            if ((action == null || actions.Contains(action)) &&
                (type.Contains(query, StringComparison.OrdinalIgnoreCase) || text.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                var rect = c.Rect;
                var node = new Dictionary<string, object?> { ["nodeId"] = Remember(c, owner), ["actions"] = actions,
                    ["type"] = type, ["path"] = path, ["depth"] = level, ["text"] = Arguments.Short(text, 160),
                    ["rect"] = new { x = rect.X, y = rect.Y, w = rect.Width, h = rect.Height }, ["visible"] = visible,
                    ["children"] = c.CountChildren, ["overflowsParent"] = c.Parent is { } p && !p.Rect.Contains(rect) };
                if (c.ToolTip?.SanitizedValue is { Length: > 0 } tip) node["toolTip"] = Arguments.Short(tip, 160);
                if (c is GUIScrollBar bar) node["value"] = bar.BarScroll;
                if (c is GUIListBox box) node["value"] = box.BarScroll;
                if (!filtered && ListOf(c) is { } list)
                    node["options"] = new { selectedIndex = list.SelectedIndex, count = list.Content.CountChildren,
                        items = list.Content.Children.Take(32).Select(row => Arguments.Short(OptionLabel(row), 80)).ToArray(),
                        truncated = list.Content.CountChildren > 32 };
                result.Add(node);
            }
            if (level >= depth) { if (filtered && c.CountChildren > 0) truncated = true; return; }
            foreach (var child in c.Children) { Visit(child, level + 1, path, visible, owner); if (truncated) break; }
        }
        foreach (var owner in Roots())
        {
            bool visible = true;
            for (var parent = owner.root.Parent; parent != null; parent = parent.Parent) visible &= Shown(parent);
            Visit(owner.root, 0, null, visible, owner);
            if (truncated) break;
        }
        return new(result.ToArray(), truncated);
    }

    private GUIComponent Live(int id)
    {
        if (!nodes.TryGetValue(id, out var node) || !node.Control.TryGetTarget(out var c) || !node.Root.TryGetTarget(out var root))
            throw new ApiError(404, "Stale UI node.");
        if (!Visible(c) || root != c && !root.IsParentOf(c) || !Roots().Contains((root, node.Surface)))
            throw new ApiError(409, "Control is detached or hidden.");
        return c;
    }

    internal Rectangle Bounds(int id) => Live(id).Rect;

    internal object Interact(JsonElement a)
    {
        string action = a.Text("action");
        int id;
        if (a.TryGetProperty("nodeId", out var requested)) id = requested.GetInt32();
        else
        {
            var tree = Snapshot(a, action);
            if (tree.truncated || tree.nodes.Length > 1)
                return new { handled = false, error = "Query is ambiguous or search limit reached.", candidates = tree.nodes, tree.truncated };
            if (nodes.Count == 0) throw new ApiError(404, "No matching control for " + action);
            id = nodes.Keys.Single();
        }
        var c = Live(id);
        if (!Actions(c).Contains(action)) throw new ApiError(409, "Control is disabled, readonly or does not support " + action);
        if (action == "set_text") return SetText(id, (GUITextBox)c, a);
        if (action == "scroll")
        {
            var bar = c is GUIListBox list ? list.ScrollBar : (GUIScrollBar)c;
            bar.BarScroll = a.GetProperty("value").GetSingle();
            (bar.Parent as GUIListBox)?.RecalculateChildren();
            bar.OnMoved?.Invoke(bar, bar.BarScroll);
            return new { nodeId = id, handled = true, value = bar.BarScroll };
        }
        if (action == "select")
        {
            var list = ListOf(c)!;
            int index;
            if (a.TryGetProperty("index", out var n)) index = n.GetInt32();
            else
            {
                string option = a.Text("option");
                var matches = list.Content.Children.Select((row, i) => (row, i))
                    .Where(p => OptionLabel(p.row).Equals(option, StringComparison.OrdinalIgnoreCase)).Take(33).ToArray();
                if (matches.Length == 0) throw new ApiError(404, "Option not found.");
                if (matches.Length > 1) return new { handled = false, error = "Ambiguous option.", candidates = matches.Take(32).Select(p => p.i).ToArray(), truncated = matches.Length > 32 };
                index = matches[0].i;
            }
            return Select(id, list, index);
        }
        var owner = RowOwner(c);
        bool rowSelected = owner?.AllSelected.Contains(c) == true;
        bool handled;
        if (c is GUIButton { CanBeSelected: true, RequireHold: false } b)
        {
            if (b.OnClicked == null) { b.Selected = !b.Selected; handled = true; }
            else if ((handled = b.OnClicked(b, b.UserData))) b.State = GUIComponent.ComponentState.Selected;
        }
        else if (c is GUITickBox tick)
        {
            bool old = c.Selected;
            tick.SetSelected(!old);
            handled = c.Selected != old;
        }
        else
        {
            return Select(id, owner!, owner!.Content.GetChildIndex(c));
        }
        if (owner != null && RowOwner(c) == owner && Selectable(owner) && c.Visible && c.Enabled &&
            owner.AllSelected.Contains(c) == rowSelected)
            owner.Select(owner.Content.GetChildIndex(c));
        return new { nodeId = id, handled, selected = c.Selected, screen = Screen.Selected?.GetType().Name,
            dialogs = GUIMessageBox.MessageBoxes.Count, inRound = Plugin.InRound };
    }

    private static object Select(int id, GUIListBox list, int index)
    {
        if (index < 0 || index >= list.Content.CountChildren) throw new ApiError(404, "Option index not found.");
        var row = list.Content.GetChild(index);
        if (!row.Visible || !row.Enabled || !row.CanBeFocused) throw new ApiError(409, "Option is hidden or disabled.");
        bool wasSelected = list.AllSelected.Contains(row);
        // A dropdown's native list forwards AfterSelected to its own selection callback.
        list.Select(index);
        bool selected = list.AllSelected.Contains(row);
        return new { nodeId = id, handled = selected || wasSelected, selected, selectedIndex = list.SelectedIndex };
    }

    private static object SetText(int id, GUITextBox box, JsonElement a)
    {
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
