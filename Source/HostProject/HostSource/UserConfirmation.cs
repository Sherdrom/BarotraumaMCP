using System.Collections.Concurrent;
using System.Text.Json;

namespace BarotraumaMCP;

internal sealed class UserConfirmation(Action<object> write)
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> pending = new();
    internal bool Supported { get; private set; }
    internal void Configure(string version, JsonElement capabilities)
    {
        Supported = version is "2025-06-18" or "2025-11-25" &&
            capabilities.TryGetProperty("elicitation", out var elicitation) && elicitation.ValueKind == JsonValueKind.Object &&
            (!elicitation.EnumerateObject().Any() ||
             (elicitation.TryGetProperty("form", out var form) && form.ValueKind == JsonValueKind.Object));
    }

    internal void Reply(JsonElement packet)
    {
        if (packet.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
            pending.TryGetValue(id.GetString()!, out var reply))
            reply.TrySetResult(!packet.TryGetProperty("error", out _) && packet.TryGetProperty("result", out var result)
                ? result.Clone() : default);
    }

    private const string Once = "once";
    internal const string Always = "always";
    internal async Task<string?> Ask(string message, CancellationToken cancellation, bool allowRenewal = true)
    {
        cancellation.ThrowIfCancellationRequested();
        string id = "trust-" + Guid.NewGuid().ToString("N");
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = reply;
        try
        {
            write(new { jsonrpc = "2.0", id, method = "elicitation/create", @params = new { message,
                requestedSchema = new { type = "object", required = new[] { "scope" },
                    properties = new { scope = new { type = "string", title = "授权范围",
                        @enum = allowRenewal ? new[] { Once, Always } : new[] { Once },
                        enumNames = allowRenewal ? new[] { "仅信任本次构建", "信任此项目后续构建的下列 DLL" } : new[] { "仅信任列出的当前 DLL 版本" } } } } } });
            var result = await reply.Task.WaitAsync(TimeSpan.FromMinutes(2), cancellation);
            if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("action", out var action) &&
                action.ValueKind == JsonValueKind.String && action.ValueEquals("accept") &&
                result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object &&
                content.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String &&
                (scope.ValueEquals(Once) || (allowRenewal && scope.ValueEquals(Always)))) return scope.GetString();
            return null;
        }
        catch (TimeoutException) { return null; }
        finally { pending.TryRemove(id, out _); }
    }
}
