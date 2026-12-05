using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace BarotraumaMCP;

internal sealed class ApiError(int status, string message, object? diagnostics = null) : Exception(message)
{
    public int Status => status;
    internal object? Diagnostics => diagnostics;
}

internal sealed record HttpReply(int Status, object? Body = null, string? Allow = null);

internal sealed class HttpBridge : IDisposable
{
    // The game's default serializer cache outlives collectible plugin assemblies.
    private readonly JsonSerializerOptions json = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private readonly Func<string, JsonElement, object> execute;
    private readonly CancellationTokenSource stopping = new();
    private readonly ConcurrentQueue<Action> pending = new();
    private readonly ConcurrentQueue<Action> frames = new();
#if CLIENT
    private JsonElement frameArgs;
    private Action<Exception?>? finishFrame;
    private Action? restoreCamera;
    private Exception? focusError;

    public void BeginDraw() { if (frames.TryDequeue(out var begin)) begin(); }

    internal void BeforeWorldDraw(Barotrauma.GameScreen screen)
    {
        if (finishFrame == null || !frameArgs.TryGetProperty("entityId", out _) || restoreCamera != null || focusError != null) return;
        try { restoreCamera = Screenshot.Focus(screen, frameArgs); }
        catch (Exception ex) { focusError = ex; }
    }

    internal void RestoreCamera() => Interlocked.Exchange(ref restoreCamera, null)?.Invoke();

    public void Draw(Exception? error)
    {
        if (finishFrame == null) return;
        if (frameArgs.TryGetProperty("entityId", out _) && restoreCamera == null)
            error ??= focusError ?? new ApiError(409, "No running game screen rendered this frame.");
        try { finishFrame(error); }
        finally
        {
            RestoreCamera();
            finishFrame = null;
            frameArgs = default;
            focusError = null;
        }
    }
#endif
    private TcpListener? listener;
    private Task? loop;

    internal HttpBridge(Func<string, JsonElement, object> execute)
    {
        this.execute = execute;
    }

    public void Start(int port)
    {
        listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        loop = Task.Run(() => Listen(listener, port, stopping.Token));
    }

    public void Update()
    {
        for (int i = 0; i < 4 && pending.TryDequeue(out var action); i++) action();
    }

    private async Task Listen(TcpListener server, int port, CancellationToken stop)
    {
        var handlers = new List<Task>();
        try
        {
            while (true)
            {
                var client = await server.AcceptTcpClientAsync(stop).ConfigureAwait(false);
                handlers.RemoveAll(task => task.IsCompleted);
                if (handlers.Count >= 64)
                {
                    using (client)
                    {
                        try { await LocalHttp.Write(client.GetStream(), new(503), json, stop).ConfigureAwait(false); }
                        catch (IOException) { }
                        catch (SocketException) { }
                    }
                    continue;
                }
                handlers.Add(Handle(client, port, stop));
            }
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        finally { await Task.WhenAll(handlers).ConfigureAwait(false); }
    }

    internal async Task<object> Dispatch(string name, JsonElement body, CancellationToken stop = default, WeakReference? detached = null)
    {
#if SERVER
        if (Catalog.ClientOnly(name)) throw new ApiError(409, name + " requires a graphical client.");
#endif
        if (name != "health")
            Catalog.Validate(name, body);
        if (name == "diagnose_unload" && detached == null && body.Flag("force_gc", true)) ModTools.Collect();
        var queue = name == "capture_screenshot" ? frames : pending;
        if (queue.Count >= 64) throw new ApiError(503, "Game request queue is full.");
        var result = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        long deadline = Environment.TickCount64 + 3000;
        using var deadlineToken = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, stop);
        deadlineToken.CancelAfter(3000);
        int claimed = 0;
        using var registration = deadlineToken.Token.Register(() =>
        {
            if (Interlocked.Exchange(ref claimed, 1) == 0) result.TrySetCanceled();
        });
        queue.Enqueue(() =>
        {
            if (Interlocked.Exchange(ref claimed, 1) != 0 || Environment.TickCount64 >= deadline || stopping.IsCancellationRequested || stop.IsCancellationRequested)
            {
                result.TrySetCanceled();
                return;
            }
#if CLIENT
            if (name == "capture_screenshot")
            {
                frameArgs = body;
                finishFrame = Complete;
                return;
            }
#endif
            Complete(null);
        });
        void Complete(Exception? error)
        {
            if (error != null) { result.TrySetException(error); return; }
            try { result.TrySetResult(detached == null ? execute(name, body) : ModTools.Diagnose("", gcForced: false, detached)); }
            catch (Exception ex) { result.TrySetException(ex); }
        }
        try
        {
            var value = await result.Task.ConfigureAwait(false);
            if (value is Task<object> step)
            {
                try { return await step.WaitAsync(TimeSpan.FromSeconds(11), stopping.Token).ConfigureAwait(false); }
                catch (TimeoutException) { throw new ApiError(504, "Game stopped updating during frame step."); }
            }
            if (value is not WeakReference oldContext) return value;
            // Finalizers may need another game update. Verify collection off the render thread.
            for (int i = 0; oldContext.IsAlive && i < 12; i++)
            {
                ModTools.Collect();
                await Task.Delay(40, stop).ConfigureAwait(false);
            }
            if (oldContext.IsAlive)
            {
                // Read mutable game registries on their owning thread, after the verification frame has returned.
                var diagnostics = await Dispatch("diagnose_unload", body, stop, oldContext).ConfigureAwait(false);
                if (oldContext.IsAlive) throw new ApiError(503, "Plugin detached but contextCollected=false.", diagnostics);
            }
            return new { mod = body.Text("mod"), unloaded = true, contextCollected = true };
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested && !stop.IsCancellationRequested)
        {
            throw new ApiError(504, "Game update timed out after 3 seconds.");
        }
    }

    private async Task Handle(TcpClient client, int port, CancellationToken stop)
    {
        using (client)
        using (var input = new BufferedStream(client.GetStream()))
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            try
            {
                HttpReply reply;
                try
                {
                    timeout.CancelAfter(3000);
                    var request = await LocalHttp.Read(input, port, timeout.Token).ConfigureAwait(false);
                    timeout.CancelAfter(Timeout.Infinite);
                    reply = (request.Method, request.Path) switch
                    {
                        ("GET", "/health") => new(200, await Dispatch("health", default).ConfigureAwait(false)),
                        ("POST", var path) when path.StartsWith("/tools/", StringComparison.Ordinal) =>
                            new(200, await Dispatch(path[7..], JsonSerializer.Deserialize<JsonElement>(request.Body, json), stop).ConfigureAwait(false)),
                        _ => new(404)
                    };
                }
                catch (Exception ex) when (ex is ArgumentException or JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
                { reply = new(400, new { error = ex.Message }); }
                catch (ApiError ex) { reply = new(ex.Status, ex.Diagnostics == null ? new { error = ex.Message }
                    : new { error = ex.Message, contextCollected = false, diagnostics = ex.Diagnostics }); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { reply = new(408); }
                catch (Exception ex) when (!stop.IsCancellationRequested) { reply = new(500, new { error = ex.Message }); }
                timeout.CancelAfter(3000);
                await LocalHttp.Write(client.GetStream(), reply, json, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
        }
    }

    public void Dispose()
    {
#if CLIENT
        Draw(new ObjectDisposedException(nameof(HttpBridge)));
#endif
        stopping.Cancel();
        listener?.Stop();
        if (loop == null) stopping.Dispose();
        else _ = loop.ContinueWith(_ => stopping.Dispose(), TaskScheduler.Default);
    }
}
