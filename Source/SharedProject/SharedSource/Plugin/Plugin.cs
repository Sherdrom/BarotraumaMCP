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
    internal readonly Telemetry Stats = new();
    private ISimpleHookService? hooks;
    private NetworkMetrics? network;
    private RuntimeProfiler? profiler;
    internal readonly TestInput Input = new();
#if CLIENT
    private static readonly System.Reflection.FieldInfo WaitForKeyHit = AccessTools.Field(typeof(GameMain), "waitForKeyHit");
    private readonly UiTools ui = new();
    internal bool Driving => Time.Paused || Input.Active && Simulation.InWorld;
#endif
    private readonly ConsoleLog logs = new();
    private HttpBridge? bridge;
    private Harmony? harmony;
    private string workspace = "";

    public void Init()
    {
#if SERVER
        const string portVariable = "BAROTRAUMA_MCP_SERVER_PORT", defaultPort = "27096";
#else
        const string portVariable = "BAROTRAUMA_MCP_PORT", defaultPort = "27095";
#endif
        if (!int.TryParse(Environment.GetEnvironmentVariable(portVariable) ?? defaultPort, out int port) || port is < 1 or > 65535)
            throw new ArgumentException("Invalid " + portVariable);
        workspace = Path.GetFullPath(PluginServiceProvider.GetService<IContentPackageRetrievalService>().ContentPackage.Dir);
        harmony = PluginServiceProvider.GetService<IHarmonyProvider>().GetHarmony();
        bridge = new HttpBridge(Execute);
        try
        {
            active = this;
            logs.Start();
            hooks = PluginServiceProvider.GetService<ISimpleHookService>();
            hooks.RegisterHook<PluginOnPostUpdateDelegate>(Time.EndFixedStep);
            hooks.RegisterHook<PluginRoundEndedDelegate>(_ => EndSession());
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Character), nameof(Character.Control), [typeof(float), typeof(Camera)]),
                prefix: new HarmonyMethod(typeof(TestInput), nameof(TestInput.BeforeControl)),
                postfix: new HarmonyMethod(typeof(TestInput), nameof(TestInput.AfterControl)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Character), nameof(Character.DoInteractionUpdate)),
                prefix: new HarmonyMethod(typeof(TestInput), nameof(TestInput.BeforeInteraction)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Character), nameof(Character.Update), [typeof(float), typeof(Camera)]),
                postfix: new HarmonyMethod(typeof(TestInput), nameof(TestInput.EndActorUpdate)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Character), nameof(Character.IsKeyHit), [typeof(InputType)]),
                postfix: new HarmonyMethod(typeof(TestInput), nameof(TestInput.KeyHit)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Character), nameof(Character.IsKeyDown), [typeof(InputType)]),
                postfix: new HarmonyMethod(typeof(TestInput), nameof(TestInput.KeyDown)));
#if SERVER
            hooks.RegisterHook<PluginOnPreUpdateDelegate>(_ => BeforeUpdate());
            hooks.RegisterHook<PluginOnPostUpdateDelegate>(_ => Stats.EndUpdate());
            ServerRound.Patch(harmony);
            harmony.Patch(AccessTools.DeclaredMethod(ConsoleLog.Native, "Update"),
                postfix: new HarmonyMethod(typeof(Plugin), nameof(OnServerConsoleUpdate)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameScreen), nameof(GameScreen.Update)),
                prefix: new HarmonyMethod(typeof(Simulation), nameof(Simulation.BeforeWorldUpdate)));
            harmony.Patch(AccessTools.PropertySetter(typeof(Character), nameof(Character.Enabled)),
                prefix: new HarmonyMethod(typeof(TestInput), nameof(TestInput.KeepActorEnabled)));
#else
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameMain), "Draw", [typeof(GameTime)]),
                prefix: new HarmonyMethod(typeof(Plugin), nameof(BeginDraw)),
                postfix: new HarmonyMethod(typeof(Plugin), nameof(OnDraw)),
                finalizer: new HarmonyMethod(typeof(Plugin), nameof(DrawFailed)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameScreen), nameof(GameScreen.Draw)),
                prefix: new HarmonyMethod(typeof(Plugin), nameof(BeforeWorldDraw)));
            // The native update-hook enumerator can still hold the target mod's delegate until Update returns.
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameMain), "Update", [typeof(GameTime)]),
                prefix: new HarmonyMethod(typeof(Plugin), nameof(BeforeUpdate)), postfix: new HarmonyMethod(typeof(Plugin), nameof(OnUpdate)),
                transpiler: new HarmonyMethod(typeof(Simulation), nameof(Simulation.UpdateLoop)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameMain).Assembly.GetType("Barotrauma.Networking.LidgrenClientPeer"), "SendPassword"),
                prefix: new HarmonyMethod(typeof(Multiplayer), nameof(Multiplayer.SupplyPassword)));
            // Client UpdateNetInput runs before Character.Control; override CursorPosition first so MP input packets carry the aimed angle.
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Character), "UpdateNetInput"),
                prefix: new HarmonyMethod(typeof(TestInput), nameof(TestInput.BeforeControl)));
#endif
            bridge.Start(port);
        }
        catch { Dispose(); throw; }
    }

    public void OnContentLoaded() { }
#if SERVER
    // Dispatch outside native hook enumeration so unloading another mod releases its delegates.
    private static void OnServerConsoleUpdate() => OnUpdate();
#else
    private static void BeginDraw() => active?.bridge?.BeginDraw();
    private static void BeforeWorldDraw(GameScreen __instance) => active?.bridge?.BeforeWorldDraw(__instance);
    private static void OnDraw() { active?.bridge?.Draw(null); active?.Stats.Draw(); }
    private static void DrawFailed(Exception? __exception) { if (__exception != null) active?.bridge?.Draw(__exception); }
#endif
    private static void BeforeUpdate()
    {
        active?.Stats.BeginUpdate();
#if CLIENT
        // Clear the native press-any-key gate once loading finishes so unattended cold launches enter the menu.
        if (GameMain.Instance is { LoadingScreenOpen: true } && GameMain.TitleScreen is { LoadState: >= 100f, PlayingSplashScreen: false })
            WaitForKeyHit.SetValue(null, false);
#endif
    }
    private static void OnUpdate()
    {
        if (active is not { } plugin) return;
#if CLIENT
        plugin.Stats.EndUpdate();
        Multiplayer.CheckPassword();
#endif
        plugin.Time.Check();
        plugin.Input.Check();
        plugin.Stats.Check();
        plugin.bridge?.Update();
    }

#if SERVER
    internal static bool InRound => GameMain.Server?.GameStarted == true && GameMain.GameSession?.IsRunning == true;
    internal static bool AtMenu => GameMain.Server != null && Screen.Selected == GameMain.NetLobbyScreen && GameMain.GameSession?.IsRunning != true;
#else
    internal static bool InRound => GameMain.GameSession?.IsRunning == true;
    internal static bool AtMenu => Screen.Selected is MainMenuScreen && !InRound && GameMain.IsSingleplayer && GameMain.Instance?.LoadingScreenOpen != true;
#endif

    private object Execute(string name, JsonElement a) => name switch
    {
        "health" => new { alive = true, pid = Environment.ProcessId, screen = Screen.Selected?.GetType().Name, inRound = InRound,
            isMultiplayer = GameMain.NetworkMember != null, connected = Multiplayer.Connected, connecting = Multiplayer.Connecting,
            localCharacterId = Multiplayer.LocalCharacterId, clientCount = Multiplayer.Count, mainMenu = AtMenu, pendingLogs = logs.Unread, seq = logs.Latest },
        "multiplayer" => MultiplayerAction(a),
        "diff_entity" => Inspect.Snapshots(a),
        "get_console_logs" => logs.Read(a),
        "list_mods" => ModTools.List(),
        "diagnose_unload" => ModTools.Diagnose(a.Text("mod", ""), a.Flag("force_gc", true)),
        "plugin_unload" or "plugin_load" => ModTools.Change(name, a.Text("mod"), workspace, logs),
        "list_harmony_patches" => Inspect.Patches(a),
        "inspect_prefab" => Inspect.Prefabs(a),
        "inspect_entity" => Inspect.Entities(a),
        "control_character" => Input.Command(a, harmony!),
#if CLIENT
        "capture_screenshot" => Screenshot.Capture(a, workspace, ui, bridge!.RestoreCamera),
        "inspect_ui" => ui.Inspect(a),
        "interact_ui" => ui.Interact(a),
#endif
        "pause_game" => Time.Pause(a),
        "step_frames" => Time.Step(a),
        "get_perf_stats" => Stats.Perf(),
        "network_metrics" => (network ??= new(hooks!)).Command(a, harmony!),
        "profile_runtime" => (profiler ??= new(Stats, harmony!.Id)).Command(a),
        "combat_metrics" => Stats.Command(a, harmony!),
        "set_hull_state" or "set_character_state" or "cleanup_entities" or "start_sub_test" or "end_round" or "spawn_item" or "spawn_character" or "set_component_field" or "run_console_command"
            => Sandbox.Execute(name, a, logs, workspace),
        _ => throw new ApiError(404, "Unknown game tool.")
    };

    private object MultiplayerAction(JsonElement a)
    {
        string action = a.Text("action");
        if (action == "clients") return Multiplayer.Clients();
#if CLIENT
        if (action == "connect") return Multiplayer.Connect(a);
        bool disconnected = GameMain.Client != null;
        if (disconnected)
        {
            EndSession();
            Multiplayer.ClearPassword();
            GameMain.QuitToMainMenu(save: false);
        }
        return new { disconnected, connected = Multiplayer.Connected, mainMenu = AtMenu };
#else
        throw new ApiError(409, "Connect and disconnect require a graphical client.");
#endif
    }

    private void EndSession()
    {
        Time.Clear();
        Input.Stop();
        Stats.Stop();
        profiler?.Stop();
        network?.Stop();
    }

    public void Dispose()
    {
        EndSession();
#if CLIENT
        Multiplayer.ClearPassword();
        ui.Clear();
#endif
        logs.Stop();
        if (active == this) active = null;
        bridge?.Dispose();
        bridge = null;
        harmony?.UnpatchSelf();
        harmony = null;
    }
}
