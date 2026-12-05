using System.Text.Json;

namespace BarotraumaMCP;

internal static class Arguments
{
    public static string Text(this JsonElement args, string key, string? fallback = null)
    {
        if (!args.TryGetProperty(key, out var value)) return fallback ?? throw new ArgumentException($"Missing {key}.");
        return value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()! : throw new ArgumentException($"Expected text for {key}.");
    }

    public static int Int(this JsonElement args, string key, int fallback, int min, int max)
    {
        if (!args.TryGetProperty(key, out var v)) return fallback;
        return v.TryGetInt32(out int n) && n >= min && n <= max ? n : throw new ArgumentException($"{key} must be {min}..{max}.");
    }

    public static float Number(this JsonElement args, string key, float fallback)
    {
        if (!args.TryGetProperty(key, out var v)) return fallback;
        float n = v.GetSingle();
        return float.IsFinite(n) ? n : throw new ArgumentException($"Expected a finite {key}.");
    }

    public static bool Flag(this JsonElement args, string key, bool fallback = false) =>
        args.TryGetProperty(key, out var v) ? v.GetBoolean() : fallback;

    public static string Short(string? s, int max) => s == null ? "" : s.Length <= max ? s : s[..max] + "…";
}
