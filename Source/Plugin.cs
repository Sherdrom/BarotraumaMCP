using System.Text.Json;
using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace BarotraumaMCP;

public sealed class Plugin : IBarotraumaPlugin
{
    private static Plugin? active;
    private readonly ConsoleLog logs = new();
    private HttpBridge? bridge;
    private Harmony? harmony;
    private string workspace = "";

    public void Init()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("BAROTRAUMA_MCP_PORT") ?? "27095", out int port) || port is < 1 or > 65535)
            throw new ArgumentException("Invalid BAROTRAUMA_MCP_PORT.");
        workspace = Path.GetFullPath(PluginServiceProvider.GetService<IContentPackageRetrievalService>().ContentPackage.Dir);
        harmony = PluginServiceProvider.GetService<IHarmonyProvider>().GetHarmony();
        bridge = new HttpBridge(Execute);
        try
        {
            active = this;
            harmony.Patch(AccessTools.DeclaredMethod(ConsoleLog.Native, "NewMessage", [typeof(string), typeof(Color), typeof(bool), typeof(bool)]),
                postfix: new HarmonyMethod(typeof(Plugin), nameof(OnLog)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameMain), "Draw", [typeof(GameTime)]),
                postfix: new HarmonyMethod(typeof(Plugin), nameof(OnDraw)));
            // The native update-hook enumerator can still hold the target mod's delegate until Update returns.
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameMain), "Update", [typeof(GameTime)]),
                postfix: new HarmonyMethod(typeof(Plugin), nameof(OnUpdate)));
            bridge.Start(port);
        }
        catch { Dispose(); throw; }
    }

    public void OnContentLoaded() { }
    private static void OnLog(string msg, Color color, bool isError) => active?.logs.Add(msg, color, isError);
    private static void OnDraw() => active?.bridge?.Draw();
    private static void OnUpdate() => active?.bridge?.Update();

    internal static bool InRound => GameMain.GameSession?.IsRunning == true;
    internal static bool AtMenu => Screen.Selected is MainMenuScreen && !InRound && GameMain.IsSingleplayer;

    private object Execute(string name, JsonElement a) => name switch
    {
        "health" => new { alive = true, pid = Environment.ProcessId, screen = Screen.Selected?.GetType().Name, inRound = InRound,
            mainMenu = AtMenu, pendingLogs = logs.Unread, seq = logs.Latest },
        "get_console_logs" => logs.Read(a),
        "list_mods" => ModTools.List(),
        "plugin_unload" or "plugin_load" => ModTools.Change(name, a.Text("mod"), workspace, logs),
        "list_harmony_patches" => Inspect.Patches(a),
        "inspect_prefab" => Inspect.Prefabs(a),
        "inspect_entity" => Inspect.Entities(a),
        "inspect_ui" => Inspect.UI(a),
        "capture_screenshot" => Screenshot.Capture(a, workspace),
        "start_sub_test" or "end_round" or "spawn_item" or "spawn_character" or "set_component_field" or "run_console_command"
            => Sandbox.Execute(name, a, logs),
        _ => throw new ApiError(404, "Unknown game tool.")
    };

    public void Dispose()
    {
        if (active == this) active = null;
        bridge?.Dispose();
        bridge = null;
        harmony?.UnpatchSelf();
        harmony = null;
    }
}
