using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace BarotraumaMCP;

internal sealed class ConsoleLog
{
    internal static readonly Type Native = typeof(Barotrauma.GameMain).Assembly.GetType("Barotrauma.DebugConsole", true)!;
    internal static readonly Action<string> Command = Native.GetMethod("ExecuteCommand", [typeof(string)])!.CreateDelegate<Action<string>>();
    private sealed record Entry(long seq, string level, DateTimeOffset time, string text);
    private readonly Queue<Entry> entries = new();
    private readonly Queue<Entry> diagnostics = new();
    private long lastWarningDropped, lastErrorDropped;
    private readonly NamedEvent<ColoredText> messages = (NamedEvent<ColoredText>)AccessTools.Field(Native, "MessageHandler").GetValue(null)!;
    private readonly Identifier subscription = "BarotraumaMCP.ConsoleLog".ToIdentifier();
    private readonly ConditionalWeakTable<string, object> imported = new();

    internal void Start()
    {
        lock (entries)
        {
            messages.Register(subscription, OnMessage);
            var history = (List<ColoredText>)AccessTools.Field(Native, "Messages").GetValue(null)!;
            var pending = (ConcurrentQueue<ColoredText>)AccessTools.Field(Native, "queuedMessages").GetValue(null)!;
            foreach (var m in history) Add(m);
            foreach (var m in pending.ToArray())
            {
                // NewMessage enqueues before notifying. Both copies share its freshly formatted Time string.
                imported.TryAdd(m.Time, string.Empty);
                Add(m);
            }
        }
    }

    internal void Stop()
    {
        messages.Deregister(subscription);
        lock (entries) imported.Clear();
    }
    private void OnMessage(ColoredText m)
    {
        lock (entries) { if (!imported.Remove(m.Time)) Add(m); }
    }
    private long latest, readThrough;
    internal long Latest { get { lock (entries) return latest; } }
    internal int Unread { get { lock (entries) return entries.Count(e => e.seq > readThrough); } }

    internal bool LoaderException(long since, string? assembly)
    {
        // FinalizePluginLoad catches exceptions in OnContentLoaded and only reports them via DebugConsole.
        lock (entries) return diagnostics.Any(e => e.seq > since && e.level == "error" &&
            e.text.Contains($"Plugin {assembly} threw an unhandled exception.", StringComparison.Ordinal));
    }

    private void Add(ColoredText m)
    {
        string level = m.IsError || m.Color == Color.Red ? "error" : m.Color == Color.Yellow ? "warning" : "info";
        if (entries.Count == 512) entries.Dequeue();
        var entry = new Entry(++latest, level, DateTimeOffset.Parse(m.Time, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal).ToUniversalTime(), Arguments.Short(m.Text, 2048));
        entries.Enqueue(entry);
        if (level == "info") return;
        if (diagnostics.Count == 256)
        {
            var dropped = diagnostics.Dequeue();
            if (dropped.level == "warning") lastWarningDropped = dropped.seq;
            else lastErrorDropped = dropped.seq;
        }
        diagnostics.Enqueue(entry);
    }

    internal object Read(JsonElement a)
    {
        long since = a.TryGetProperty("since", out var s) ? s.GetInt64() : 0;
        string level = a.Text("level", "all");
        if (since < 0 || level is not ("all" or "warning" or "error")) throw new ArgumentException("Invalid since or level.");
        return Slice(since, level, a.Int("limit", 100, 1, 200), markRead: true, query: a.Text("query", ""));
    }

    internal object Slice(long since, string level = "all", int limit = 100, bool markRead = false, string query = "")
    {
        lock (entries)
        {
            var buffer = level == "all" ? entries : diagnostics;
            long dropped = level switch
            {
                "warning" => lastWarningDropped, "error" => lastErrorDropped,
                "diagnostics" => Math.Max(lastWarningDropped, lastErrorDropped), _ => latest - entries.Count
            };
            var matches = buffer.Where(e => e.seq > since && (level is "all" or "diagnostics" || level == e.level) &&
                e.text.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(limit + 1).ToArray();
            bool more = matches.Length > limit;
            long cursor = more ? matches[limit - 1].seq : latest;
            if (markRead) readThrough = Math.Max(readThrough, cursor);
            return new { entries = matches.Take(limit).ToArray(), seq = cursor, more,
                truncated = since < dropped };
        }
    }
}
