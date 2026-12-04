using System.Text.Json;
using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace BarotraumaMCP;

public sealed class Plugin : IBarotraumaPlugin
{
    private static Plugin? active;
    internal static Plugin? Active => active;
    internal readonly Simulation Time = new();
    internal readonly TestInput Input = new();
    internal readonly Telemetry Stats = new();
    private readonly UiTools ui = new();
    internal bool Driving => Time.Paused || Input.Active && Simulation.InWorld;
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
            logs.Start();
            var hooks = PluginServiceProvider.GetService<ISimpleHookService>();
            hooks.RegisterHook<PluginOnPostUpdateDelegate>(Time.EndFixedStep);
            hooks.RegisterHook<PluginRoundEndedDelegate>(_ => EndSession());
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameMain), "Draw", [typeof(GameTime)]),
                postfix: new HarmonyMethod(typeof(Plugin), nameof(OnDraw)));
            // The native update-hook enumerator can still hold the target mod's delegate until Update returns.
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameMain), "Update", [typeof(GameTime)]),
                prefix: new HarmonyMethod(typeof(Plugin), nameof(BeforeUpdate)), postfix: new HarmonyMethod(typeof(Plugin), nameof(OnUpdate)),
                transpiler: new HarmonyMethod(typeof(Simulation), nameof(Simulation.UpdateLoop)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Character), nameof(Character.Control), [typeof(float), typeof(Camera)]),
                prefix: new HarmonyMethod(typeof(TestInput), nameof(TestInput.BeforeControl)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Character), nameof(Character.IsKeyDown), [typeof(InputType)]),
                postfix: new HarmonyMethod(typeof(TestInput), nameof(TestInput.KeyDown)));
            bridge.Start(port);
        }
        catch { Dispose(); throw; }
    }

    public void OnContentLoaded() { }
    private static void OnDraw() { active?.Stats.Draw(); active?.bridge?.Draw(); }
    private static void BeforeUpdate() => active?.Stats.BeginUpdate();
    private static void OnUpdate()
    {
        if (active is not { } plugin) return;
        plugin.Stats.EndUpdate();
        plugin.Time.Check();
        plugin.Input.Check();
        plugin.Stats.Check();
        plugin.bridge?.Update();
    }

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
        "inspect_ui" => ui.Inspect(a),
        "click_ui" => ui.Click(a),
        "pause_game" => Time.Pause(a),
        "step_frames" => Time.Step(a),
        "control_character" => Input.Command(a, harmony!),
        "get_perf_stats" => Stats.Perf(),
        "combat_metrics" => Stats.Command(a, harmony!),
        "capture_screenshot" => Screenshot.Capture(a, workspace),
        "start_sub_test" or "end_round" or "spawn_item" or "spawn_character" or "set_component_field" or "run_console_command"
            => Sandbox.Execute(name, a, logs),
        _ => throw new ApiError(404, "Unknown game tool.")
    };

    private void EndSession()
    {
        Time.Clear();
        Input.Stop();
        Stats.Stop();
    }

    public void Dispose()
    {
        EndSession();
        ui.Clear();
        logs.Stop();
        if (active == this) active = null;
        bridge?.Dispose();
        bridge = null;
        harmony?.UnpatchSelf();
        harmony = null;
    }
}
