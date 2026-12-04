using System.Text.Json;
using Microsoft.Xna.Framework;

namespace BarotraumaMCP;

internal sealed class ConsoleLog
{
    internal static readonly Type Native = typeof(Barotrauma.GameMain).Assembly.GetType("Barotrauma.DebugConsole", true)!;
    internal static readonly Action<string> Command = Native.GetMethod("ExecuteCommand", [typeof(string)])!.CreateDelegate<Action<string>>();
    private sealed record Entry(long seq, string level, DateTimeOffset time, string text);
    private readonly Queue<Entry> entries = new();
    private long latest, readThrough;
    internal long Latest { get { lock (entries) return latest; } }
    internal int Unread { get { lock (entries) return entries.Count(e => e.seq > readThrough); } }

    internal bool LoaderException(long since, string? assembly)
    {
        // FinalizePluginLoad catches exceptions in OnContentLoaded and only reports them via DebugConsole.
        lock (entries) return entries.Any(e => e.seq > since && e.level == "error" &&
            e.text.Contains($"Plugin {assembly} threw an unhandled exception.", StringComparison.Ordinal));
    }

    internal void Add(string text, Color color, bool isError)
    {
        string level = isError || color == Color.Red ? "error" : color == Color.Yellow ? "warning" : "info";
        lock (entries)
        {
            if (entries.Count == 512) entries.Dequeue();
            entries.Enqueue(new(++latest, level, DateTimeOffset.UtcNow, Arguments.Short(text, 2048)));
        }
    }

    internal object Read(JsonElement a)
    {
        long since = a.TryGetProperty("since", out var s) ? s.GetInt64() : 0;
        string level = a.Text("level", "all");
        if (since < 0 || level is not ("all" or "warning" or "error")) throw new ArgumentException("Invalid since or level.");
        return Slice(since, level, a.Int("limit", 100, 1, 200), markRead: true);
    }

    internal object Slice(long since, string level = "all", int limit = 100, bool markRead = false)
    {
        lock (entries)
        {
            var matches = entries.Where(e => e.seq > since && (level == "all" || level == e.level ||
                (level == "diagnostics" && e.level != "info"))).Take(limit + 1).ToArray();
            bool more = matches.Length > limit;
            long cursor = more ? matches[limit - 1].seq : latest;
            if (markRead) readThrough = Math.Max(readThrough, cursor);
            return new { entries = matches.Take(limit).ToArray(), seq = cursor, more,
                truncated = entries.TryPeek(out var first) && since < first.seq - 1 };
        }
    }
}
