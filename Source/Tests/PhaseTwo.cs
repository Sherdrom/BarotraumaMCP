using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace Smoke;

internal static class PhaseTwo
{
    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static void Select(Screen screen) => typeof(Screen).GetProperty(nameof(Screen.Selected))!.SetValue(null, screen);
    public static void RestoreMenu()
    {
        GameMain.GameSession = null;
        AccessTools.Field(typeof(Character), "controlled").SetValue(null, null);
        Select(Bare<MainMenuScreen>());
    }
    private sealed class CounterScreen : GameScreen
    {
        internal int Updates;
        public override void Update(double dt)
        {
            Updates++;
            var timer = typeof(GameSession).GetProperty(nameof(GameSession.RoundDuration))!;
            timer.SetValue(GameMain.GameSession, GameMain.GameSession.RoundDuration + (float)dt);
        }
    }

    internal static void Run(Assembly plugin, HostClient rpc, Action<Task> pump, Action tick, bool full)
    {
        JsonElement Call(string name, object? args = null)
        {
            var task = rpc.Value(name, args);
            pump(task);
            return task.Result;
        }
        void Fails(string name, object args, string why) => pump(rpc.Fails(name, args, why));

        Fails("pause_game", new { paused = true }, "single-player");
        Fails("step_frames", new { }, "single-player");
        Fails("control_character", new { action = "shoot" }, "running round");
        Fails("combat_metrics", new { action = "start" }, "running round");
        var perf = Call("get_perf_stats");
        Program.Check(perf.GetProperty("lastUpdateMs").GetDouble() > 0 && perf.GetProperty("maxUpdateMs").GetDouble() >= perf.GetProperty("lastUpdateMs").GetDouble()
            && perf.GetProperty("managedBytes").GetInt64() > 0 && perf.GetProperty("gcCollections").GetArrayLength() == 3 &&
            perf.GetProperty("characters").GetInt32() == Character.CharacterList.Count, "native performance snapshot");

        if (full)
        {
            var weak = Buttons(Call, Fails, rpc, pump);
            for (int i = 0; weak.IsAlive && i < 10; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
            Program.Check(!weak.IsAlive, "latest UI snapshot allows a detached button to be collected");
        }

        var session = Bare<GameSession>();
        typeof(GameSession).GetProperty("IsRunning")!.SetValue(session, true);
        GameMain.GameSession = session;
        var screen = Bare<CounterScreen>();
        Select(screen);
        Character MakeActor()
        {
            var c = Bare<Character>();
            var h = Bare<CharacterHealth>();
            AccessTools.Field(typeof(CharacterHealth), "Character").SetValue(h, c);
            AccessTools.Field(typeof(CharacterHealth), "vitality").SetValue(h, 100f);
            AccessTools.Field(typeof(CharacterHealth), "stunAffliction").SetValue(h, Bare<Affliction>());
            typeof(Character).GetProperty("CharacterHealth")!.SetValue(c, h);
            AccessTools.Field(typeof(Character), "keys").SetValue(c, Enum.GetValues<InputType>().Select(i => new Key(i)).ToArray());
            return c;
        }
        var actor = MakeActor();
        var health = actor.CharacterHealth;
        AccessTools.Field(typeof(Character), "controlled").SetValue(null, actor);
        const ushort otherActorId = 60501;
        var allEntities = (Dictionary<ushort, Entity>)AccessTools.Field(typeof(Entity), "dictionary").GetValue(null)!;
        var otherActor = MakeActor();
        allEntities.Add(otherActorId, otherActor);
        GameMain.Client = Bare<Barotrauma.Networking.GameClient>();
        try
        {
            Fails("pause_game", new { paused = true }, "single-player");
            Fails("cleanup_entities", new { remove_dead = true }, "single-player");
            Fails("control_character", new { action = "shoot", characterId = otherActorId }, "own character");
            var netInput = AccessTools.DeclaredMethod(typeof(Character), "UpdateNetInput");
            Program.Check(Harmony.GetPatchInfo(netInput)?.Prefixes.Any(p => p.PatchMethod.Name == "BeforeControl") == true,
                "UpdateNetInput patched to override cursor before MP packet packing");
            Call("control_character", new { action = "shoot", aim = new { x = 40, y = -20 }, duration_ms = 1000 });
            AccessTools.Method(plugin.GetType("BarotraumaMCP.TestInput"), "BeforeControl").Invoke(null, [actor]);
            tick();
            Program.Check(actor.IsKeyDown(InputType.Aim) && actor.IsKeyDown(InputType.Shoot) && actor.CursorWorldPosition == new Vector2(40, -20),
                "control_character aims and shoots own character on multiplayer client");
            Call("control_character", new { action = "clear" });
            Program.Check(!actor.IsKeyDown(InputType.Aim) && !actor.IsKeyDown(InputType.Shoot), "control_character clears on multiplayer client");
            Program.Check(Call("combat_metrics", new { action = "start" }).GetProperty("active").GetBoolean(), "combat_metrics runs on multiplayer client");
            tick();
            Program.Check(Call("combat_metrics", new { action = "read" }).GetProperty("active").GetBoolean(), "combat_metrics stays active on multiplayer client");
            Program.Check(!Call("combat_metrics", new { action = "stop" }).GetProperty("active").GetBoolean(), "combat_metrics stops cleanly on multiplayer client");
            // In headless Smoke, Bare<GameClient> has null networking internals; assert run_console_command reaches DebugConsole instead of hitting the 409 single-player gate.
            var mpConsole = rpc.Call("run_console_command", new { command = "mcp_mp_console_probe" });
            pump(mpConsole);
            string mpConsoleText = mpConsole.Result.GetProperty("content")[0].GetProperty("text").GetString()!;
            Program.Check(!mpConsoleText.Contains("single-player", StringComparison.OrdinalIgnoreCase), "run_console_command bypasses single-player gate on multiplayer client");
        }
        finally { GameMain.Client = null; allEntities.Remove(otherActorId); }
        Fails("step_frames", new { }, "Pause the game");
        Fails("control_character", new { action = "shoot", characterId = 60000 }, "No able");
        Fails("control_character", new { action = "reload" }, "inventory");
        Fails("control_character", new { action = "select_slot", slot = 0 }, "inventory");
        Call("pause_game", new { paused = true });
        var simulation = plugin.GetType("BarotraumaMCP.Simulation")!;
        var paused = AccessTools.Method(simulation, "IsPaused").CreateDelegate<Func<GameMain, bool>>();
        var update = AccessTools.Method(simulation, "UpdateScreen").CreateDelegate<Action<Screen, double>>();
        var game = Bare<GameMain>();
        Program.Check(paused(game), "test pause gates fixed updates");
        void Step(object args, int expected)
        {
            int before = screen.Updates;
            var receipt = rpc.Value("step_frames", args);
            var timeout = System.Diagnostics.Stopwatch.StartNew();
            while (!receipt.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(8))
            {
                for (int i = 0; i < 5; i++)
                {
                    if (!paused(game)) update(screen, Timing.Step);
                    Program.TickNativeHooks();
                }
                tick(); Thread.Sleep(2);
            }
            var result = receipt.GetAwaiter().GetResult();
            Program.Check(screen.Updates - before == expected && paused(game) && result.GetProperty("frames").GetInt32() == expected &&
                Math.Abs(result.GetProperty("roundTime").GetDouble() - screen.Updates * Timing.Step) < 1e-5,
                $"exactly {expected} fixed updates with five updates per catch-up batch");
        }
        Step(new { }, 1);
        Step(new { frames = 3 }, 3);
        Step(new { frames = 60 }, 60);
        Program.Check(!Call("pause_game", new { paused = false }).GetProperty("paused").GetBoolean() && !paused(game), "explicit resume restores native pause state");
        Call("pause_game", new { paused = true });
        Call("inspect_ui", new { max_depth = 0 });
        Call("inspect_entity", new { query = "missing" });
        Fails("capture_screenshot", new { }, "No graphics device"); // Draw serviced the request in the paused, headless client.
        Call("control_character", new { action = "shoot", aim = new { x = 25, y = -50 }, duration_ms = 1000 });
        AccessTools.Method(plugin.GetType("BarotraumaMCP.TestInput"), "BeforeControl").Invoke(null, [actor]);
        Program.Check(actor.IsKeyDown(InputType.Aim) && actor.IsKeyDown(InputType.Shoot) && actor.CursorWorldPosition == new Vector2(25, -50),
            "native key queries and cursor follow test input");
        Call("control_character", new { action = "clear" });
        Program.Check(!actor.IsKeyDown(InputType.Shoot) && !actor.IsKeyDown(InputType.Aim) && actor.CursorPosition == Vector2.Zero, "clear releases keys and cursor");
        Call("control_character", new { action = "shoot", duration_ms = 16 });
        Thread.Sleep(25); tick();
        Program.Check(!actor.IsKeyDown(InputType.Shoot), "wall-clock input expiry while paused");
        Call("control_character", new { action = "shoot", shots = 2 });
        var launch = AccessTools.Method(plugin.GetType("BarotraumaMCP.TestInput"), "Launched");
        launch.Invoke(null, [false, actor]);
        launch.Invoke(null, [true, actor]);
        Program.Check(actor.IsKeyDown(InputType.Shoot), "shot limit keeps trigger until requested count");
        launch.Invoke(null, [true, actor]);
        Program.Check(!actor.IsKeyDown(InputType.Shoot), "shot limit releases trigger");
        Call("control_character", new { action = "shoot" });
        typeof(CharacterHealth).GetProperty("IsParalyzed")!.SetValue(health, true); tick();
        Program.Check(!actor.IsKeyDown(InputType.Aim), "incapacitation releases input");
        typeof(CharacterHealth).GetProperty("IsParalyzed")!.SetValue(health, false);
        const ushort targetId = 60500;
        var entities = (Dictionary<ushort, Entity>)AccessTools.Field(typeof(Entity), "dictionary").GetValue(null)!;
        var hull = Bare<Hull>();
        entities.Add(targetId, hull);
        try
        {
            Call("control_character", new { action = "aim", targetEntityId = targetId });
            var control = AccessTools.Method(plugin.GetType("BarotraumaMCP.TestInput"), "BeforeControl");
            foreach (int x in new[] { 75, 150 })
            {
                AccessTools.Field(typeof(MapEntity), "rect").SetValue(hull, new Rectangle(x, 60, 16, 16));
                control.Invoke(null, [actor]);
                Program.Check(actor.CursorWorldPosition == hull.WorldPosition && actor.CursorWorldPosition.X >= x, "aim follows current target position");
            }
            typeof(Entity).GetProperty("Removed")!.SetValue(hull, true);
            tick();
            Program.Check(!actor.IsKeyDown(InputType.Aim), "removing the tracked target clears input");
        }
        finally { entities.Remove(targetId); }

        var attack = AccessTools.Method(typeof(Character), nameof(Character.ApplyAttack));
        bool Sampling() => Harmony.GetPatchInfo(attack)?.Postfixes.Any(p => p.PatchMethod.Name == "AfterCharacter") == true;
        Program.Check(!Sampling() && !Call("combat_metrics", new { action = "read" }).GetProperty("active").GetBoolean(), "idle combat hooks absent");
        Call("combat_metrics", new { action = "start" });
        Program.Check(Sampling(), "start installs native attack hooks");
        var telemetry = plugin.GetType("BarotraumaMCP.Telemetry")!;
        CombatSamples(telemetry, actor);
        GameMain.PerformanceCounter ??= new PerformanceCounter();
        GameMain.PerformanceCounter.Update(0.02);
        var draw = AccessTools.Method(plugin.GetType("BarotraumaMCP.Plugin"), "OnDraw");
        draw.Invoke(null, null);
        var sample = Call("combat_metrics", new { action = "read" });
        Program.Check(sample.GetProperty("minimumFps").GetDouble() == 50 && sample.GetProperty("gcDelta").GetArrayLength() == 3, "render samples and GC deltas in window");
        var events = sample.GetProperty("hitEvents");
        Program.Check(sample.GetProperty("shotsFired").GetInt32() == 1 && sample.GetProperty("hits").GetInt32() == 51 &&
            events.GetArrayLength() == 50 && sample.GetProperty("totalStructureDamage").GetDouble() == 50 &&
            sample.GetProperty("totalVitalityDamage").GetDouble() == 15 &&
            events[49].GetProperty("afflictions")[0].GetProperty("delta").GetDouble() == 8 &&
            events[49].GetProperty("healthPercent").GetDouble() == 85, "combat callbacks aggregate applied deltas and bound the event history");
        sample = Call("combat_metrics", new { action = "stop" });
        Program.Check(!Sampling() && !sample.GetProperty("active").GetBoolean(), "stop detaches native attack hooks");
        Program.Check(Call("combat_metrics", new { action = "start", reset = true }).GetProperty("hits").GetInt32() == 0, "new combat window resets samples");
        Call("control_character", new { action = "shoot", aim = new { x = 12, y = 3 }, shots = 12 });
        if (full)
        {
            typeof(GameSession).GetProperty("RoundEnding")!.SetValue(session, true);
            tick();
            Program.Check(!Sampling() && !actor.IsKeyDown(InputType.Aim) && !paused(game), "round end releases simulation, input and telemetry");
            RestoreMenu();
        }
        // Second unload runs with pause, virtual input and combat hooks still active.
    }

    // Supply known before/after native state to the installed callbacks without starting physics or SDL.
    private static void CombatSamples(Type telemetry, Character target)
    {
        var attack = Bare<Attack>();
        var shot = AccessTools.Method(telemetry, "Shot");
        shot.Invoke(null, [false]); shot.Invoke(null, [true]);
        var wall = Bare<Structure>();
        var prefab = Bare<StructurePrefab>();
        AccessTools.Field(typeof(StructurePrefab), "<Name>k__BackingField").SetValue(prefab, (LocalizedString)"fixture wall");
        AccessTools.Field(typeof(MapEntity), "Prefab").SetValue(wall, prefab);
        var section = new WallSection(new Rectangle(0, 0, 32, 32), wall);
        typeof(Structure).GetProperty("Sections")!.SetValue(wall, new[] { section });
        wall.MaxHealth = 100;
        var wallHit = AccessTools.Method(telemetry, "AfterWall");
        for (int i = 0; i < 50; i++)
        {
            section.damage++;
            wallHit.Invoke(null, [wall, target, attack, new AttackResult(4), (float)i]);
        }
        var health = target.CharacterHealth;
        var afflictions = AccessTools.Field(typeof(CharacterHealth), "afflictions");
        var map = (System.Collections.IDictionary)Activator.CreateInstance(afflictions.FieldType)!;
        afflictions.SetValue(health, map);
        typeof(CharacterHealth).GetProperty("MaxVitality")!.SetValue(health, 100f);
        object?[] before = [target, null];
        AccessTools.Method(telemetry, "BeforeCharacter").Invoke(null, before);
        var injury = Bare<Affliction>();
        var affliction = Bare<AfflictionPrefab>();
        AccessTools.Field(typeof(Prefab), "Identifier").SetValue(affliction, "testinjury".ToIdentifier());
        AccessTools.Field(typeof(Affliction), "Prefab").SetValue(injury, affliction);
        AccessTools.Field(typeof(Affliction), "_strength").SetValue(injury, 8f);
        map.Add(injury, null);
        AccessTools.Field(typeof(CharacterHealth), "vitality").SetValue(health, 85f);
        // The native constructor for a limb hit gained an argument between the reference pack and the installed game.
        object hit = new AttackResult(0);
        typeof(AttackResult).GetField(nameof(AttackResult.HitLimb))!.SetValue(hit, Bare<Limb>());
        AccessTools.Method(telemetry, "AfterCharacter").Invoke(null, [target, attack, target, hit, before[1]]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Buttons(Func<string, object?, JsonElement> call, Action<string, object, string> fails, HostClient rpc, Action<Task> pump)
    {
        var frame = new GUIFrame(new RectTransform(new Point(120, 80), isFixedSize: true), style: null);
        GUIMessageBox.MessageBoxes.Add(frame);
        try
        {
            GUIButton Button() => new(new RectTransform(new Point(100, 22), frame.RectTransform, isFixedSize: true), style: null);
            var button = Button(); var second = Button();
            int clicks = 0;
            button.UserData = frame;
            button.OnClicked = (b, data) => { clicks++; return b == button && data == frame; };
            var nodes = call("inspect_ui", new { query = "GUIButton" }).GetProperty("nodes");
            int id = nodes[0].GetProperty("nodeId").GetInt32();
            Program.Check(nodes[0].GetProperty("clickable").GetBoolean() && call("click_ui", new { nodeId = id }).GetProperty("handled").GetBoolean() && clicks == 1,
                "native GUIButton.OnClicked receives button and UserData");
            button.Visible = false; fails("click_ui", new { nodeId = id }, "hidden"); button.Visible = true;
            button.Enabled = false; fails("click_ui", new { nodeId = id }, "disabled"); button.Enabled = true;
            var ambiguous = rpc.Call("click_ui", new { query = "GUIButton" }); pump(ambiguous);
            var reply = ambiguous.Result;
            Program.Check(reply.GetProperty("isError").GetBoolean() && JsonDocument.Parse(reply.GetProperty("content")[0].GetProperty("text").GetString()!)
                .RootElement.GetProperty("candidates").GetArrayLength() == 2 && clicks == 1, "ambiguous click returns candidates without invoking callbacks");
            fails("click_ui", new { nodeId = id }, "stale");
            second.Visible = false;
            Program.Check(call("click_ui", new { query = "GUIButton" }).GetProperty("handled").GetBoolean() && clicks == 2, "unique query invokes one callback");
            var toggle = new GUITickBox(new RectTransform(new Point(100, 22), frame.RectTransform, isFixedSize: true), "test", style: null);
            int changes = 0;
            toggle.OnSelected = box => { changes++; return box.Selected; };
            Program.Check(call("click_ui", new { query = "GUITickBox" }).GetProperty("selected").GetBoolean() && changes == 1,
                "native tick box toggles and calls OnSelected once");
            int fresh = call("inspect_ui", new { query = "GUIButton" }).GetProperty("nodes")[0].GetProperty("nodeId").GetInt32();
            frame.RemoveChild(button);
            fails("click_ui", new { nodeId = fresh }, "detached");
            var ipBox = new GUITextBox(new RectTransform(new Point(110, 22), frame.RectTransform, isFixedSize: true), "", style: null);
            int textChanges = 0;
            ipBox.OnTextChanged += (_, _) => { textChanges++; return true; };
            var boxNodes = call("inspect_ui", new { query = "GUITextBox" }).GetProperty("nodes");
            int boxId = boxNodes[0].GetProperty("nodeId").GetInt32();
            var typed = call("set_ui_text", new { nodeId = boxId, text = "127.0.0.1:27015" });
            Program.Check(boxNodes[0].GetProperty("editable").GetBoolean() && typed.GetProperty("handled").GetBoolean() &&
                typed.GetProperty("text").ValueEquals("127.0.0.1:27015") && ipBox.Text == "127.0.0.1:27015" && textChanges == 1,
                "set_ui_text updates GUITextBox and invokes OnTextChanged");
            Program.Check(call("set_ui_text", new { nodeId = boxId, text = "" }).GetProperty("text").ValueEquals("") && ipBox.Text == "",
                "set_ui_text supports clearing text with empty string");
            ipBox.Readonly = true; fails("set_ui_text", new { nodeId = boxId, text = "x" }, "readonly"); ipBox.Readonly = false;
            var pwdBox = new GUITextBox(new RectTransform(new Point(110, 22), frame.RectTransform, isFixedSize: true), "", style: null) { Censor = true };
            int submits = 0;
            pwdBox.OnEnterPressed = (_, value) => { submits++; return value == "s3cr3t"; };
            var ambiguousBox = rpc.Call("set_ui_text", new { query = "GUITextBox", text = "nope" }); pump(ambiguousBox);
            Program.Check(ambiguousBox.Result.GetProperty("isError").GetBoolean() && JsonDocument.Parse(ambiguousBox.Result.GetProperty("content")[0].GetProperty("text").GetString()!)
                .RootElement.GetProperty("candidates").GetArrayLength() == 2 && submits == 0, "ambiguous set_ui_text returns candidates");
            ipBox.Visible = false;
            var submitted = call("set_ui_text", new { query = "GUITextBox", text = "s3cr3t", submit = true });
            Program.Check(submitted.GetProperty("submitted").GetBoolean() && submitted.GetProperty("censored").GetBoolean() &&
                submitted.GetProperty("text").ValueEquals("•••") && pwdBox.Text == "s3cr3t" && submits == 1,
                "set_ui_text submits password box and masks censored text in reply");
            return new(button);
        }
        finally { GUIMessageBox.MessageBoxes.Remove(frame); }
    }
}
