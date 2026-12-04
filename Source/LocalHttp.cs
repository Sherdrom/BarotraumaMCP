using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace BarotraumaMCP;

// HttpListener routes by Host before invoking handlers on macOS. Bind the socket to loopback
// and validate the original headers here so an untrusted Host always receives 403.
internal sealed record LocalHttp(string Method, string Path, Dictionary<string, string> Headers, byte[] Body)
{
    private const int MaxBytes = 16 * 1024;

    public static async Task<LocalHttp> Read(BufferedStream input, int port, CancellationToken token)
    {
        var line = new byte[MaxBytes];
        int headerBudget = MaxBytes;
        async Task<string> ReadLine()
        {
            for (int i = 0; i < headerBudget; i++)
            {
                await input.ReadExactlyAsync(line.AsMemory(i, 1), token).ConfigureAwait(false);
                if (line[i] != '\n') continue;
                if (i == 0 || line[i - 1] != '\r') throw new ApiError(400, "Expected CRLF.");
                headerBudget -= i + 1;
                return Encoding.Latin1.GetString(line, 0, i - 1);
            }
            throw new ApiError(431, "HTTP headers too large.");
        }

        string[] start = (await ReadLine().ConfigureAwait(false)).Split(' ');
        if (start.Length != 3 || !start[1].StartsWith('/') || start[2] is not ("HTTP/1.1" or "HTTP/1.0"))
            throw new ApiError(400, "Invalid HTTP request line.");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string field;
        while ((field = await ReadLine().ConfigureAwait(false)).Length != 0)
        {
            int colon = field.IndexOf(':');
            if (colon <= 0 || !field[..colon].All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c)))
                throw new ApiError(400, "Invalid HTTP header.");
            string name = field[..colon], value = field[(colon + 1)..].Trim(' ', '\t');
            if (name.Equals("Origin", StringComparison.OrdinalIgnoreCase)) throw new ApiError(403, "Origin is not allowed.");
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) &&
                (headers.ContainsKey(name) || !(value is "127.0.0.1" || value == $"127.0.0.1:{port}" ||
                    value.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                    value.Equals($"localhost:{port}", StringComparison.OrdinalIgnoreCase))))
                throw new ApiError(403, "Invalid Host.");
            if (value.Any(c => char.IsControl(c) && c != '\t')) throw new ApiError(400, "Invalid header value.");
            if (!headers.TryAdd(name, value)) headers[name] += "," + value;
        }
        if (!headers.ContainsKey("Host")) throw new ApiError(403, "Expected a local Host.");
        string path = start[1].Split('?')[0];
        byte[] body = [];
        if (start[0] == "POST")
        {
            if (!string.Equals(headers.GetValueOrDefault("Content-Type")?.Split(';')[0].Trim(),
                "application/json", StringComparison.OrdinalIgnoreCase)) throw new ApiError(415, "Expected application/json.");
            string? transfer = headers.GetValueOrDefault("Transfer-Encoding");
            string? length = headers.GetValueOrDefault("Content-Length");
            if (transfer != null && (!transfer.Equals("chunked", StringComparison.OrdinalIgnoreCase) || length != null))
                throw new ApiError(400, "Invalid HTTP body framing.");
            if (transfer == null)
            {
                if (length == null) throw new ApiError(411, "Expected Content-Length or chunked body.");
                if (!long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out long size))
                    throw new ApiError(400, "Invalid Content-Length.");
                if (size > MaxBytes) throw new ApiError(413, "JSON body exceeds 16 KiB.");
                body = new byte[(int)size];
            }
            if (string.Equals(headers.GetValueOrDefault("Expect"), "100-continue", StringComparison.OrdinalIgnoreCase))
            {
                await input.UnderlyingStream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), token).ConfigureAwait(false);
            }
            if (transfer == null) await input.ReadExactlyAsync(body, token).ConfigureAwait(false);
            else
            {
                using var chunks = new MemoryStream();
                while (true)
                {
                    string hex = (await ReadLine().ConfigureAwait(false)).Split(';')[0];
                    if (!ulong.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var size))
                        throw new ApiError(400, "Invalid chunk size.");
                    if (size > (ulong)(MaxBytes - chunks.Length)) throw new ApiError(413, "JSON body exceeds 16 KiB.");
                    if (size == 0)
                    {
                        while ((await ReadLine().ConfigureAwait(false)).Length != 0) { }
                        break;
                    }
                    await input.ReadExactlyAsync(line.AsMemory(0, (int)size), token).ConfigureAwait(false);
                    chunks.Write(line, 0, (int)size);
                    if ((await ReadLine().ConfigureAwait(false)).Length != 0) throw new ApiError(400, "Expected end of chunk.");
                }
                body = chunks.ToArray();
            }
        }
        return new(start[0], path, headers, body);
    }

    public static async Task Write(NetworkStream stream, HttpReply reply, JsonSerializerOptions json, CancellationToken token)
    {
        byte[] body = reply.Body == null ? [] : JsonSerializer.SerializeToUtf8Bytes(WireJson.Value(reply.Body), json);
        using var status = new HttpResponseMessage((HttpStatusCode)reply.Status);
        var header = new StringBuilder($"HTTP/1.1 {reply.Status} {status.ReasonPhrase}\r\nConnection: close\r\n");
        if (reply.Status != 204) header.Append($"Content-Length: {body.Length}\r\n");
        if (reply.Body != null) header.Append("Content-Type: application/json; charset=utf-8\r\n");
        if (reply.Allow != null) header.Append($"Allow: {reply.Allow}\r\n");
        header.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header.ToString()), token).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, token).ConfigureAwait(false);
    }
}
