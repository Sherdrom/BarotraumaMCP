using System.Text;
using System.Text.Json;
using BarotraumaMCP;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
using var game = new GameHost();
string[] versions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
var empty = JsonSerializer.SerializeToElement(new { });
bool initialized = false, ready = false;
using var toolGate = new SemaphoreSlim(1);
var pending = new List<Task>();
var stdout = new object();
// Keep tools/list schemas flat for MCP clients that reject top-level oneOf/allOf while Catalog.Validate enforces full combinations.
var advertisedTools = Array.ConvertAll(Catalog.Tools, tool => new
{
    name = tool.GetProperty("name").GetString(),
    description = tool.GetProperty("description").GetString(),
    inputSchema = tool.GetProperty("inputSchema").EnumerateObject()
        .Where(p => p.Name is not ("oneOf" or "allOf"))
        .ToDictionary(p => p.Name, p => p.Value)
});
void Write(object packet)
{
    string json = JsonSerializer.Serialize(packet);
    lock (stdout) Console.WriteLine(json);
}
async Task RunTool(JsonElement id, string name, JsonElement args)
{
    await toolGate.WaitAsync();
    try
    {
        object result;
        try { Catalog.Validate(name, args); result = await game.Call(name, args); }
        catch (Exception ex) { result = GameHost.Text(ex.Message, true); }
        Write(new { jsonrpc = "2.0", id, result });
    }
    finally { toolGate.Release(); }
}
while (await Console.In.ReadLineAsync() is { } line)
{
    JsonElement? id = null;
    object Error(int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
    object Result(object result) => new { jsonrpc = "2.0", id, result };
    object response;
    try
    {
        using var document = JsonDocument.Parse(line);
        var r = document.RootElement;
        if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("jsonrpc", out var version) ||
            version.ValueKind != JsonValueKind.String || !version.ValueEquals("2.0") ||
            !r.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
            response = Error(-32600, "Invalid JSON-RPC request.");
        else if (!r.TryGetProperty("id", out var requestId))
        {
            if (initialized && method.ValueEquals("notifications/initialized")) ready = true;
            continue;
        }
        else if (requestId.ValueKind != JsonValueKind.String && !(requestId.ValueKind == JsonValueKind.Number && requestId.TryGetInt64(out _)))
            response = Error(-32600, "Invalid request ID.");
        else
        {
            id = requestId.Clone();
            var p = r.TryGetProperty("params", out var parameters) ? parameters : empty;
            if (p.ValueKind != JsonValueKind.Object) response = Error(-32602, "Expected named parameters.");
            else switch (method.GetString())
            {
                case "initialize" when !initialized:
                    string offered = p.Text("protocolVersion");
                    if (p.GetProperty("capabilities").ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected capabilities.");
                    var info = p.GetProperty("clientInfo");
                    _ = info.Text("name"); _ = info.Text("version");
                    initialized = true;
                    response = Result(new { protocolVersion = versions.Contains(offered) ? offered : versions[0],
                        capabilities = new { tools = empty }, serverInfo = new { name = "barotrauma-dev", version = "1.0.0" } });
                    break;
                case "ping": response = Result(empty); break;
                case "initialize": response = Error(-32600, "Already initialized."); break;
                case "tools/list" when ready: response = Result(new { tools = advertisedTools }); break;
                case "tools/call" when ready:
                    string name = p.Text("name");
                    var a = p.TryGetProperty("arguments", out var argsValue) ? argsValue : empty;
                    pending.RemoveAll(task => task.IsCompletedSuccessfully);
                    if (pending.Count < 64)
                    {
                        pending.Add(RunTool(id.Value, name, a.Clone()));
                        continue;
                    }
                    response = Result(GameHost.Text("Host tool queue is full.", true));
                    break;
                default: response = ready ? Error(-32601, "Method not found.") : Error(-32002, "Complete initialization first."); break;
            }
        }
    }
    catch (JsonException ex) { response = Error(-32700, ex.Message); }
    catch (Exception ex) { response = Error(-32602, ex.Message); }
    Write(response);
}
await Task.WhenAll(pending);
