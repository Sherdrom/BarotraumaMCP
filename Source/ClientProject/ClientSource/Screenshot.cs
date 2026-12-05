using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace BarotraumaMCP;

internal static class Screenshot
{
    private static readonly System.Reflection.FieldInfo CameraField = AccessTools.Field(typeof(GameScreen), "cam");
    private static readonly Func<object, object> CopyCamera = AccessTools.Method(typeof(object), "MemberwiseClone").CreateDelegate<Func<object, object>>();

    internal static Action Focus(GameScreen screen, JsonElement a)
    {
        if (!Simulation.InRoundScreen || screen != Screen.Selected) throw new ApiError(409, "Requires a running round on the game screen.");
        if (Entity.FindEntityByID(a.GetProperty("entityId").GetUInt16()) is not { Removed: false } target)
            throw new ApiError(404, "Screenshot entity not found.");
        // Keep the original matrices, interpolation history and zoom limits intact across the draw.
        var original = screen.Cam;
        var camera = (Camera)CopyCamera(original);
        camera.Position = target.WorldPosition;
        if (a.TryGetProperty("zoom", out var z))
        {
            float zoom = z.GetSingle();
            camera.MinZoom = Math.Min(camera.MinZoom, zoom);
            camera.MaxZoom = Math.Max(camera.MaxZoom, zoom);
            camera.Zoom = zoom;
        }
        camera.UpdateTransform(interpolate: false, updateListener: false);
        var sound = GameMain.SoundManager;
        var listener = sound?.ListenerPosition;
        CameraField.SetValue(screen, camera);
        return () =>
        {
            CameraField.SetValue(screen, original);
            if (listener.HasValue) sound!.ListenerPosition = listener.Value;
        };
    }

    internal static Rectangle Region(JsonElement a, UiTools ui, Rectangle rect)
    {
        if (a.TryGetProperty("nodeId", out var id))
        {
            var box = ui.Bounds(id.GetInt32());
            if (box.Width <= 0 || box.Height <= 0) throw new ApiError(409, "UI node has empty bounds.");
            int padding = a.Int("padding", 8, 0, 200);
            box.Inflate(padding, padding);
            var clipped = Rectangle.Intersect(rect, box);
            if (clipped.IsEmpty) throw new ApiError(409, "UI node is outside the backbuffer.");
            return clipped;
        }
        if (a.TryGetProperty("crop", out var crop))
        {
            int x = crop.Int("x", 0, 0, rect.Width - 1), y = crop.Int("y", 0, 0, rect.Height - 1);
            int w = crop.Int("width", 0, 0, rect.Width - x), h = crop.Int("height", 0, 0, rect.Height - y);
            rect = new Rectangle(x, y, w == 0 ? rect.Width - x : w, h == 0 ? rect.Height - y : h);
        }
        return rect;
    }

    internal static object Capture(JsonElement a, string workspace, UiTools ui, Action restoreCamera)
    {
        var device = GameMain.Instance?.GraphicsDevice ?? throw new ApiError(409, "No graphics device.");
        var pp = device.PresentationParameters;
        var rect = Region(a, ui, new Rectangle(0, 0, pp.BackBufferWidth, pp.BackBufferHeight));
        var pixels = new Color[checked(rect.Width * rect.Height)];
        try { device.GetBackBufferData(rect, pixels, 0, pixels.Length); }
        finally { restoreCamera(); }
        return Encode(pixels, rect.Width, rect.Height, a, workspace);
    }

    internal static object Encode(Color[] pixels, int width, int height, JsonElement a, string workspace)
    {
        int maxSide = a.Int("max_side", 1280, 1, 2560);
        double scale = Math.Min(1d, (double)maxSide / Math.Max(width, height));
        int w = Math.Max(1, (int)Math.Round(width * scale)), h = Math.Max(1, (int)Math.Round(height * scale));
        using var png = new MemoryStream();
        png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, w);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), h);
        header[8] = 8;
        header[9] = 6;
        Chunk(png, "IHDR"u8, header);
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + 4 * w];
            for (int y = 0; y < h; y++)
            {
                int start = (int)((long)y * height / h) * width;
                for (int x = 0; x < w; x++)
                {
                    var c = pixels[start + (int)((long)x * width / w)];
                    int i = 1 + x * 4;
                    row[i] = c.R; row[i + 1] = c.G; row[i + 2] = c.B; row[i + 3] = c.A;
                }
                z.Write(row);
            }
        }
        Chunk(png, "IDAT"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        Chunk(png, "IEND"u8, []);
        string? path = null;
        if (a.TryGetProperty("save_path", out _))
        {
            string input = Path.GetFullPath(a.Text("save_path"), workspace);
            string tmp = OperatingSystem.IsWindows() ? Path.TrimEndingDirectorySeparator(Path.GetTempPath()) : "/tmp";
            string resolved = new DirectoryInfo(tmp).ResolveLinkTarget(true)?.FullName ?? tmp;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string root = new[] { workspace, tmp, resolved }.FirstOrDefault(r => input.StartsWith(r + Path.DirectorySeparatorChar, comparison))
                ?? throw new ArgumentException("save_path must be inside this mod or " + tmp);
            path = Paths.Within(root, Path.GetRelativePath(root, input));
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            png.Position = 0;
            png.CopyTo(file);
        }
        return new { width = w, height = h, path, data = Convert.ToBase64String(png.GetBuffer(), 0, (int)png.Length) };
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int i = 0; i < 8; i++) c = (c >> 1) ^ ((c & 1) == 0 ? 0 : 0xedb88320u);
        return c;
    }).ToArray();

    private static void Chunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> bytes)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, bytes.Length);
        output.Write(word);
        output.Write(type);
        output.Write(bytes);
        uint crc = uint.MaxValue;
        foreach (byte b in type) crc = CrcTable[(crc ^ b) & 255] ^ (crc >> 8);
        foreach (byte b in bytes) crc = CrcTable[(crc ^ b) & 255] ^ (crc >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(word, ~crc);
        output.Write(word);
    }
}
