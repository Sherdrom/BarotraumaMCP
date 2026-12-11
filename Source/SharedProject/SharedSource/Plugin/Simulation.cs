using System.Reflection.Emit;
using System.Text.Json;
using Barotrauma;
using HarmonyLib;

namespace BarotraumaMCP;

internal sealed class Simulation
{
    internal static bool InRoundScreen =>
        GameMain.GameSession is { IsRunning: true, RoundEnding: false }
        && Screen.Selected is GameScreen;
    internal static bool InWorld =>
#if CLIENT
        GameMain.IsSingleplayer &&
#endif
        InRoundScreen;
    internal static void RequireWorld()
    {
#if CLIENT
        if (!InWorld) throw new ApiError(409, "Requires a running single-player round on the game screen.");
#else
        if (!InWorld) throw new ApiError(409, "Requires a running server round.");
#endif
    }
    internal static void RequireRoundScreen()
    {
#if CLIENT
        if (!InRoundScreen) throw new ApiError(409, "Requires a running round on the game screen.");
#else
        if (!InRoundScreen) throw new ApiError(409, "Requires a running server round.");
#endif
    }

    private GameSession? session;
    private TaskCompletionSource<object>? request;
    private int wanted, completed;
    private bool updated;
#if SERVER
    private bool accelerated;
#endif
    private long deadline;
    internal bool Paused => session != null && session == GameMain.GameSession && InWorld;

    internal object Pause(JsonElement a)
    {
        RequireWorld();
        bool paused = a.GetProperty("paused").GetBoolean();
        if (paused) session = GameMain.GameSession;
        else Clear();
        return new { paused, roundTime = GameMain.GameSession.RoundDuration };
    }

    internal Task<object> Step(JsonElement a)
    {
        RequireWorld();
        int frames = a.Int("frames", 1, 1, 60);
        if (!Paused || request != null) throw new ApiError(409, "Pause the game and finish any outstanding step first.");
#if SERVER
        accelerated = a.Flag("accelerated");
        if (accelerated && GameMain.Server is not { ConnectedClients.Count: 0 })
            throw new ApiError(409, "Accelerated stepping requires an empty dedicated server.");
#else
        if (a.Flag("accelerated")) throw new ApiError(409, "Accelerated stepping requires an empty dedicated server.");
#endif
        wanted = frames;
        completed = 0;
        updated = false;
        deadline = Environment.TickCount64 + 10000;
        request = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return request.Task;
    }

    internal void Check()
    {
        if (session != null && !Paused) Clear();
        if (request != null && Environment.TickCount64 >= deadline) Cancel("Frame step timed out");
    }

    internal void EndFixedStep(float dt)
    {
        if (!updated || request == null) return;
        updated = false;
        if (++completed < wanted)
        {
#if SERVER
            // GameMain subtracts one step immediately after this hook. Queue exactly one more
            // full native update without changing dt or skipping server, coroutine or plugin hooks.
            if (accelerated && GameMain.Server is { ConnectedClients.Count: 0 })
                Timing.Accumulator = Math.Max(Timing.Accumulator, 2 * Timing.Step);
#endif
            return;
        }
#if CLIENT
        Timing.Alpha = 1;
#endif
        request.SetResult(new { frames = completed, roundTime = session!.RoundDuration, paused = true });
        request = null;
    }

    private void Cancel(string reason)
    {
        request?.TrySetException(new ApiError(409, $"{reason} after {completed} of {wanted} frames."));
        request = null;
        updated = false;
    }

    internal void Clear()
    {
        Cancel("Frame step interrupted");
        session = null;
    }

#if SERVER
    internal static bool BeforeWorldUpdate()
    {
        var time = Plugin.Active?.Time;
        if (time?.Paused != true) return true;
        time.updated = time.request != null;
        return time.updated;
    }
#else
    // Only replace the simulation decisions inside the fixed loop. Draw, GUI, native pause state and the HTTP pump stay live.
    internal static IEnumerable<CodeInstruction> UpdateLoop(IEnumerable<CodeInstruction> instructions)
    {
        var pause = AccessTools.PropertyGetter(typeof(GameMain), nameof(GameMain.Paused));
        var screen = AccessTools.DeclaredMethod(typeof(Screen), nameof(Screen.Update), [typeof(double)]);
        var focus = AccessTools.Field(typeof(GameSettings.Config), "PauseOnFocusLost");
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(pause))
                yield return new CodeInstruction(instruction) { opcode = OpCodes.Call, operand = AccessTools.Method(typeof(Simulation), nameof(IsPaused)) };
            else if (instruction.Calls(screen))
                yield return new CodeInstruction(instruction) { opcode = OpCodes.Call, operand = AccessTools.Method(typeof(Simulation), nameof(UpdateScreen)) };
            else
            {
                yield return instruction;
                if (instruction.LoadsField(focus))
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Simulation), nameof(PauseOnFocusLost)));
            }
        }
    }

    private static bool PauseOnFocusLost(bool setting) => setting && Plugin.Active?.Driving != true;
    private static bool IsPaused(GameMain game)
    {
        var plugin = Plugin.Active;
        if (plugin?.Time.Paused == true)
        {
            plugin.Time.Check();
            return plugin.Time.request == null;
        }
        if (plugin?.Input.Active == true && InWorld && !GameMain.WindowActive && GUI.PauseMenuOpen)
            return false;
        return game.Paused;
    }

    private static void UpdateScreen(Screen screen, double dt)
    {
        screen.Update(dt);
        var time = Plugin.Active?.Time;
        if (screen is GameScreen && time?.request != null && time.Paused) time.updated = true;
    }
#endif
}
