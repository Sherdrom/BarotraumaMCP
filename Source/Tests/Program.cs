using System.Net;
using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace Smoke;

internal static class Program
{
    internal static string Platform => OperatingSystem.IsMacOS() ? "Mac" : OperatingSystem.IsWindows() ? "Windows" : "Linux";
    internal static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
    static int Main(string[] args)
    {
        try { Run(args); return 0; } catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
    private static void Run(string[] args)
    {
        string root = Environment.CurrentDirectory, game = Path.GetFullPath("../..");
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            string path = Path.Combine(game, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        string scratch = Directory.CreateDirectory(Path.Combine(root, "Source/obj/smoke-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // Fixture mods use their own deployment paths instead of inheriting Source/Directory.Build.props.
            File.WriteAllText(Path.Combine(scratch, "Directory.Build.props"), "<Project />");
            Directory.SetCurrentDirectory(scratch);
            if (args is ["--dedicated"])
            {
                DedicatedChecks.LiveServer(root, scratch, game, Path.Combine(root, "MCPHost/BarotraumaMCPHost.dll")).GetAwaiter().GetResult();
                return;
            }
            ExerciseHost(root, scratch, game);
            DedicatedChecks.Run(root, scratch, game).GetAwaiter().GetResult();
        }
        finally { Directory.SetCurrentDirectory(root); Directory.Delete(scratch, true); }
    }

    private static void ExerciseHost(string root, string scratch, string game)
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        int port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        Environment.SetEnvironmentVariable("BAROTRAUMA_MCP_PORT", port.ToString());
        string host = Path.Combine(root, "MCPHost", "BarotraumaMCPHost.dll");
        foreach (var version in new[] { "2024-11-05", "2025-03-26", "2025-06-18" })
        {
            using var older = new HostClient(host, scratch, port);
            older.Handshake(version).GetAwaiter().GetResult();
        }
        HostClient.CheckBuildTrust(host, scratch, port).GetAwaiter().GetResult();
        using var rpc = new HostClient(host, scratch, port);
        rpc.Handshake("2025-11-25").GetAwaiter().GetResult();
        rpc.CheckCatalog().GetAwaiter().GetResult();
        HostClient.CheckTwoPeers(host, scratch).GetAwaiter().GetResult();
        var offline = rpc.Value("game_status").Result;
        Check(!offline.GetProperty("online").GetBoolean() && offline.GetProperty("approvalStatus").ValueKind == JsonValueKind.Null,
            "host available before game without attributing offline status to approval");
        string pkgDir = Directory.CreateDirectory("LocalMods/BarotraumaMCP").FullName;
        Directory.CreateSymbolicLink(Path.Combine(pkgDir, "bin"), Path.Combine(root, "bin"));
        foreach (string name in new[] { "filelist.xml", "PluginInfo.xml" }) File.Copy(Path.Combine(root, name), Path.Combine(pkgDir, name));
        // Verify macOS executable-path matching without starting the player's application.
        string fixtureDir = Directory.CreateDirectory("LocalMods/ProcessFixture").FullName;
        File.WriteAllText(Path.Combine(fixtureDir, "Barotrauma.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
              <OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework><RollForward>Major</RollForward>
              <OutputPath>../../</OutputPath><AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
            </PropertyGroup></Project>
            """);
        File.WriteAllText(Path.Combine(fixtureDir, "Program.cs"), "System.Console.WriteLine(\"ready\"); System.Console.ReadLine();");
        rpc.Value("build_mod", new { mod = "ProcessFixture", project = "Barotrauma.csproj" }).GetAwaiter().GetResult();
        var fixture = new ProcessStartInfo(Path.Combine(scratch, OperatingSystem.IsWindows() ? "Barotrauma.exe" : "Barotrauma")) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
        using (var sleeper = Process.Start(fixture)!)
        {
            try
            {
                Check(sleeper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).Result == "ready", "isolated process fixture started");
                var status = rpc.Value("game_status").GetAwaiter().GetResult();
                Check(status.GetProperty("running").GetBoolean() && status.GetProperty("pids").EnumerateArray().Any(id => id.GetInt32() == sleeper.Id) &&
                    !status.GetProperty("online").GetBoolean(), "matched macOS process by executable path while its plugin was offline");
                CheckApproval(rpc, pkgDir);
            }
            finally { sleeper.StandardInput.Close(); if (!sleeper.WaitForExit(3000)) sleeper.Kill(); }
        }
        HostClient.CheckDeployedDlls(host, scratch, port, fixture).GetAwaiter().GetResult();
        rpc.Fails("list_mods", new { }, "offline").Wait();
        File.WriteAllText("crashreport-old.log", "older");
        File.SetLastWriteTimeUtc("crashreport-old.log", DateTime.UtcNow.AddDays(-1));
        File.WriteAllText("crashreport.log", "stack trace");
        var crash = rpc.Value("read_crash_logs", new { limit = 1, max_chars = 5 }).Result;
        Check(crash.GetArrayLength() == 1 && crash[0].GetProperty("text").ValueEquals("stack") && crash[0].GetProperty("truncated").GetBoolean(), "offline newest crash log and truncation");
        File.WriteAllText("servercrashreport.log", "server fixture");
        var serverCrash = rpc.Value("read_crash_logs", new { target = "server" }).Result;
        Check(serverCrash.GetArrayLength() == 1 && serverCrash[0].GetProperty("text").ValueEquals("server fixture"), "server crash logs isolated from client reports");
        string dummy = Directory.CreateDirectory("LocalMods/Dummy").FullName;
        CreateDummy(dummy, game);
        var build = rpc.Value("build_mod", new { mod = "Dummy", configuration = "Debug" }).Result;
        Check(build.GetProperty("exitCode").GetInt32() == 0 && build.GetProperty("elapsedMs").GetInt64() > 0, "offline build of real plugin project");
        rpc.Fails("build_mod", new { mod = "../Dummy" }, "folder").Wait();
        rpc.Fails("build_mod", new { mod = "Dummy", project = "../escape.csproj" }, "relative path").Wait();
        File.WriteAllText(Path.Combine(dummy, "Dummy.sln"), """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Dummy", "Dummy.csproj", "{1BBD53C1-E993-4BEE-BABD-80DD206FD950}"
            EndProject
            Global
                GlobalSection(SolutionConfigurationPlatforms) = preSolution
                    Debug|Any CPU = Debug|Any CPU
                EndGlobalSection
                GlobalSection(ProjectConfigurationPlatforms) = postSolution
                    {1BBD53C1-E993-4BEE-BABD-80DD206FD950}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
                    {1BBD53C1-E993-4BEE-BABD-80DD206FD950}.Debug|Any CPU.Build.0 = Debug|Any CPU
                EndGlobalSection
            EndGlobal
            """);
        File.WriteAllText(Path.Combine(dummy, "Dummy.slnf"), """{"solution":{"path":"Dummy.sln","projects":["Dummy.csproj"]}}""");
        foreach (string project in new[] { "Dummy.sln", "Dummy.slnf" })
        {
            var dll = Path.Combine(dummy, "bin/Debug/net8.0/Dummy.dll");
            File.Delete(dll);
            Check(rpc.Value("build_mod", new { mod = "Dummy", project }).Result.GetProperty("exitCode").GetInt32() == 0 &&
                File.Exists(dll), "offline build recreates dummy DLL through " + project);
            rpc.Fails("build_mod", new { mod = "Dummy", project = "../" + project }, "relative path").Wait();
            File.CreateSymbolicLink(Path.Combine(dummy, "linked-" + project), Path.Combine(dummy, project));
            rpc.Fails("build_mod", new { mod = "Dummy", project = "linked-" + project }, "symbolic").Wait();
        }
        rpc.Fails("build_mod", new { mod = "Dummy", project = "Dummy.cs" }, ".csproj").Wait();
        Directory.CreateSymbolicLink("LocalMods/link", scratch);
        rpc.Fails("build_mod", new { mod = "link" }, "symbolic").Wait();

        var mcp = Package(pkgDir);
        var target = Package(dummy);
        var dummyFile = target.Files.OfType<PluginInfoFile>().Single();
        var mcpFile = mcp.Files.OfType<PluginInfoFile>().Single();
        var talent = target.Files.OfType<TalentsFile>().Single();
        // No SDL window or enabled player packages. Supply only the menu identity and fixture package list.
        typeof(Screen).GetProperty("Selected")!.SetValue(null, RuntimeHelpers.GetUninitializedObject(typeof(MainMenuScreen)));
        var blank = Path.GetFullPath("core.xml");
        File.WriteAllText(blank, "<contentpackage name='SmokeCore' corepackage='true' gameversion='1.15.40.0'/>");
        var core = new CorePackage(XDocument.Load(blank), blank);
        typeof(ContentPackageManager.EnabledPackages).GetProperty("Core")!.SetValue(null, core);
        File.WriteAllText("smoke-style.xml", "<style><GUIFrame/><GUIScrollBar><GUIFrameVertical/><GUIFrameHorizontal/></GUIScrollBar><GUIDropDown><GUIButton/></GUIDropDown></style>");
        var styles = new UIStyleFile(core, ContentPath.FromRaw(core, Path.GetFullPath("smoke-style.xml")));
        styles.LoadFile();
        var regular = (List<RegularPackage>)ContentPackageManager.EnabledPackages.Regular;
        regular.AddRange([mcp, target]);
        talent.LoadFile();
        dummyFile.LoadFile();
        dummyFile.FinalizeLoad();
        try
        {
            Check(File.ReadAllText("dummy-state") == "ready-v1", "native loader initialized dummy v1");
            for (int cycle = 1; cycle <= 2; cycle++)
            {
                var weak = ExercisePlugin(mcpFile, rpc, port, pkgDir, dummy, cycle == 1);
                for (int i = 0; weak.IsAlive && i < 60; i++)
                {
                    GC.Collect(); GC.WaitForPendingFinalizers(); Thread.Sleep(30);
                }
                Check(!weak.IsAlive, $"cycle {cycle}: MCP PluginLoadContext collected");
                Check(!rpc.Value("game_status").Result.GetProperty("online").GetBoolean(), "same stdio host remains usable after unload");
            }
        }
        finally { dummyFile.UnloadFile(); talent.UnloadFile(); styles.UnloadFile(); regular.Clear(); }
    }

    private static void CheckApproval(HostClient rpc, string pkgDir)
    {
        void Expect(string state, string reason)
        {
            var status = rpc.Value("game_status").GetAwaiter().GetResult();
            Check(status.GetProperty("approvalStatus").ValueEquals(state) && status.GetProperty("reason").GetString()!.Contains(reason),
                "offline game_status reports " + state);
        }
        string dll = Path.Combine(pkgDir, "bin", Platform, "Client/BarotraumaMCPClient.dll");
        string hash = Md5Hash.CalculateForFile(dll, Md5Hash.StringHashOptions.BytePerfect).StringRepresentation;
        Directory.CreateDirectory("Data");
        void Save(string path, string approved) =>
            new XElement("ApprovedAssemblies", new XElement("ApprovedAssembly", new XAttribute("filePath", path.Replace(Path.DirectorySeparatorChar, '/')),
                new XAttribute("hash", approved))).Save("Data/approvedassemblies.xml");

        Expect("Disabled", "Enable it");
        File.WriteAllText("config_player.xml", "<config><contentpackages><regularpackages><package path='LocalMods/BarotraumaMCP/filelist.xml'/></regularpackages></contentpackages></config>");
        Expect("New", "approval prompt");
        Save(dll + ".old", hash);
        Expect("Moved", "has moved");
        Save(dll, new string('0', 32));
        Expect("Modified", "has changed");
        rpc.Fails("launch_game", new { wait_ready_seconds = 1 }, "approval prompt in the game window").GetAwaiter().GetResult();
        Save(dll, hash);
        Expect("New", "BarotraumaMCPServer.dll");
        string server = Path.Combine(pkgDir, "bin", Platform, "Server/BarotraumaMCPServer.dll");
        var approvals = XDocument.Load("Data/approvedassemblies.xml");
        approvals.Root!.Add(new XElement("ApprovedAssembly", new XAttribute("filePath", server.Replace(Path.DirectorySeparatorChar, '/')),
            new XAttribute("hash", Md5Hash.CalculateForFile(server, Md5Hash.StringHashOptions.BytePerfect).StringRepresentation)));
        approvals.Save("Data/approvedassemblies.xml");
        Expect("Approved", "offline");
        rpc.Fails("launch_game", new { wait_ready_seconds = 1 }, "offline").GetAwaiter().GetResult();
    }

    private static RegularPackage Package(string dir)
    {
        var manifest = Path.Combine(dir, "filelist.xml");
        return new RegularPackage(XDocument.Load(manifest), manifest);
    }

    internal static void CreateDummy(string dir, string game, bool server = false)
    {
        var project = new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFramework", "net8.0"), new XElement("Company", "Smoke"), new XElement("Version", "1.0.0")),
            new XElement("ItemGroup", new XElement("AssemblyMetadata", new XAttribute("Include", "GameVersion"), new XAttribute("Value", "1.15.40.0")),
                new XElement("Reference", new XAttribute("Include", server ? "DedicatedServer" : "Barotrauma"), new XElement("HintPath", Path.Combine(game, server ? "DedicatedServer.dll" : "Barotrauma.dll")), new XElement("Private", "false")))));
        project.Save(Path.Combine(dir, "Dummy.csproj"));
        File.WriteAllText(Path.Combine(dir, "filelist.xml"), "<contentpackage name='Dummy' gameversion='1.15.40.0'><PluginInfo file='%ModDir%/PluginInfo.xml'/><Talents file='%ModDir%/Talent.xml'/></contentpackage>");
        File.WriteAllText(Path.Combine(dir, "Talent.xml"), "<Talents><Talent identifier='smoketalent'/></Talents>");
        File.WriteAllText(Path.Combine(dir, "PluginInfo.xml"), $"<PluginInfos><MainAssemblyInfo assemblypath='%ModDir%/bin/Debug/net8.0/Dummy.dll' platforms='Any' targets='{(server ? "Server" : "Client")}'/></PluginInfos>");
        File.WriteAllText(Path.Combine(dir, "Dummy.cs"), """
            using Barotrauma.Plugins;
            using System.IO;
            public interface IDummyMarker { }
            public class Dummy : IBarotraumaPlugin
            {
                public static void Retained() { }
                public static void Timeout(object state) { }
                public static void Exiting(object sender, System.EventArgs args) { }
                public void Init()
                {
                    PluginServiceProvider.GetService<ISimpleHookService>().RegisterHook<Barotrauma.PluginOnPostUpdateDelegate>(Tick);
                    File.AppendAllText("dummy-events", "init-v1 ");
                }
                private void Tick(float dt) { }
                public void OnContentLoaded() { File.WriteAllText("dummy-state", "ready-v1"); PluginServiceProvider.GetService<IDebugConsole>().AddWarning("dummy-v1"); }
                public void Dispose() => File.AppendAllText("dummy-events", "unload-v1 ");
            }
            """);
    }

    private static PluginOnPostUpdateDelegate[] Hooks()
    {
        var data = typeof(RegularPackage).Assembly.GetType("Barotrauma.PluginData", true)!;
        var hooks = data.GetMethod("GetHooks", BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(typeof(PluginOnPostUpdateDelegate)).Invoke(null, null);
        return ((IEnumerable<Delegate>)hooks!).Cast<PluginOnPostUpdateDelegate>().ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void TickNativeHooks()
    {
        foreach (var hook in Hooks()) hook(0.016f);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ExercisePlugin(PluginInfoFile file, HostClient rpc, int port, string pkgDir, string dummy, bool full)
    {
        string[] Owners() => Harmony.GetAllPatchedMethods().SelectMany(m => Harmony.GetPatchInfo(m).Owners).Distinct().ToArray();
        var before = Owners();
        var nativeConsole = typeof(GameMain).Assembly.GetType("Barotrauma.DebugConsole", true)!;
        var message = AccessTools.DeclaredMethod(nativeConsole, "NewMessage", [typeof(string), typeof(Color), typeof(bool), typeof(bool)]);
        string marker = "startup-" + Guid.NewGuid();
        message.Invoke(null, [marker + "-history", Color.Yellow, false, false]);
        AccessTools.DeclaredMethod(nativeConsole, "DequeueMessages").Invoke(null, null);
        message.Invoke(null, [marker + "-pending", Color.Red, false, true]);
        file.LoadFile();
        try
        {
            file.FinalizeLoad();
            var update = AccessTools.DeclaredMethod(typeof(GameMain), "Update", [typeof(GameTime)]);
            var dispatch = Harmony.GetPatchInfo(update).Postfixes.Single(p => p.PatchMethod.Name == "OnUpdate").PatchMethod;
            var asm = dispatch.DeclaringType!.Assembly;
            var tick = dispatch.CreateDelegate<Action>();
            var begin = Harmony.GetPatchInfo(update).Prefixes.Single(p => p.PatchMethod.Name == "BeforeUpdate").PatchMethod.CreateDelegate<Action>();
            var plugin = dispatch.DeclaringType.GetField("active", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var weak = new WeakReference(AssemblyLoadContext.GetLoadContext(asm), true);
            var bridge = plugin.GetType().GetField("bridge", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(plugin)!;
            var beginDraw = AccessTools.Method(plugin.GetType(), "BeginDraw").CreateDelegate<Action>();
            var worldDraw = AccessTools.Method(plugin.GetType(), "BeforeWorldDraw").CreateDelegate<Action<GameScreen>>();
            var endDraw = AccessTools.Method(plugin.GetType(), "OnDraw").CreateDelegate<Action>();
            var failDraw = AccessTools.Method(plugin.GetType(), "DrawFailed").CreateDelegate<Action<Exception>>();
            bool failFocusedDraw = false;
            void Draw()
            {
                beginDraw();
                if (Screen.Selected is GameScreen screen)
                {
                    var original = screen.Cam;
                    worldDraw(screen);
                    if (screen.Cam != original)
                    {
                        // GameScreen.Draw starts by interpolating the camera again.
                        screen.Cam.UpdateTransform(true, false);
                        if (failFocusedDraw)
                        {
                            failFocusedDraw = false;
                            failDraw(new InvalidOperationException("draw fixture interrupted"));
                            return;
                        }
                    }
                }
                endDraw();
            }
            void Pump(Task task)
            {
                while (!task.IsCompleted) { begin(); TickNativeHooks(); tick(); Draw(); Thread.Sleep(3); }
                task.GetAwaiter().GetResult();
            }
            var status = rpc.Value("game_status"); Pump(status);
            Check(status.Result.GetProperty("online").GetBoolean() && status.Result.GetProperty("health").GetProperty("mainMenu").GetBoolean(), "real plugin health through stdio");
            var history = rpc.Value("get_console_logs", new { limit = 200, query = marker }); Pump(history);
            var early = history.Result.GetProperty("entries").EnumerateArray().Where(e => e.GetProperty("text").GetString()!.StartsWith(marker)).ToArray();
            Check(early.Length == 2 && early[0].GetProperty("text").ValueEquals(marker + "-history") && early[0].GetProperty("level").ValueEquals("warning")
                && early[1].GetProperty("text").ValueEquals(marker + "-pending") && early[1].GetProperty("level").ValueEquals("error"),
                "pre-load native history and pending queue imported once in order with severity");
            if (full)
            {
                Pump(Online(rpc, port, dummy));
                var field = bridge.GetType().GetField("execute", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var execute = (Func<string, JsonElement, object>)field.GetValue(bridge)!;
                int captures = 0;
                var encode = asm.GetType("BarotraumaMCP.Screenshot")!.GetMethod("Encode", BindingFlags.Static | BindingFlags.NonPublic)!;
                var ui = AccessTools.Field(plugin.GetType(), "ui").GetValue(plugin);
                var region = AccessTools.Method(asm.GetType("BarotraumaMCP.Screenshot"), "Region");
                field.SetValue(bridge, (Func<string, JsonElement, object>)((tool, a) =>
                {
                    if (tool != "capture_screenshot") return execute(tool, a);
                    captures++;
                    if (a.TryGetProperty("nodeId", out _))
                    {
                        var rect = (Rectangle)region.Invoke(null, BindingFlags.DoNotWrapExceptions, null, [a, ui, new Rectangle(0, 0, 32, 24)], null)!;
                        return encode.Invoke(null, [new Color[rect.Width * rect.Height], rect.Width, rect.Height, a, pkgDir])!;
                    }
                    if (a.TryGetProperty("entityId", out var entity))
                    {
                        var camera = Screen.Selected.Cam;
                        var target = Entity.FindEntityByID(entity.GetUInt16());
                        Check(camera.Position == target.WorldPosition && camera.Zoom == 4 &&
                            camera.WorldToScreen(target.WorldPosition) == new Vector2(160, 120), "entity centered in interpolated draw matrix at requested zoom");
                    }
                    return encode.Invoke(null, BindingFlags.DoNotWrapExceptions, null, [new[] { Color.Red, Color.Green, Color.Blue, Color.Yellow }, 4, 1, a, pkgDir], null)!;
                }));
                // Don't pump Draw until the first capture has already expired.
                rpc.CheckPingDuringCapture().GetAwaiter().GetResult();
                Draw();
                Check(captures == 0, "expired frame request discarded");
                string path = Path.Combine(pkgDir, "fixture.png");
                var img = rpc.Call("capture_screenshot", new { max_side = 2, save_path = path });
                Pump(img);
                PngCheck.Verify(img.Result, path);
                Check(captures == 1, "one requested frame consumed");
                Pump(rpc.Fails("capture_screenshot", new { save_path = path }, "exist"));
                Pump(rpc.Fails("capture_screenshot", new { save_path = Path.Combine(dummy, "outside.png") }, "inside this mod"));
                Pump(rpc.Fails("capture_screenshot", new { save_path = Path.Combine(pkgDir, "bin/through-link.png") }, "symbolic"));
                ScreenshotTargets(rpc, Pump, path, () => failFocusedDraw = true);
                field.SetValue(bridge, execute);
            }
            PhaseTwo.Run(asm, rpc, Pump, tick, full);
            if (!full) ProfileChecks.Run(rpc, Pump, endDraw);
            return weak;
        }
        finally
        {
            file.UnloadFile();
            if (!full && Character.Controlled is { } actor)
                Check(!actor.IsKeyDown(InputType.Aim) && !actor.IsKeyDown(InputType.Shoot), "unload releases armed character inputs");
            PhaseTwo.RestoreMenu();
            Check(before.Order().SequenceEqual(Owners().Order()) && Hooks().All(h => h.Method.DeclaringType?.Assembly.GetName().Name != "BarotraumaMCPClient"), "native unload removed all MCP Harmony owners and callbacks");
            using var client = new TcpClient();
            try { client.Connect(IPAddress.Loopback, port); throw new Exception("Port still open."); }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused) { Check(true, "unloaded port refused connections"); }
        }
    }

    private static void ScreenshotTargets(HostClient rpc, Action<Task> pump, string existingPath, Action interruptDraw)
    {
        var frame = new GUIFrame(new RectTransform(new Point(20, 10), isFixedSize: true), style: null);
        GUIMessageBox.MessageBoxes.Add(frame);
        try
        {
            var inspect = rpc.Value("inspect_ui", new { query = "GUIFrame" });
            pump(inspect);
            int nodeId = inspect.Result.GetProperty("nodes")[0].GetProperty("nodeId").GetInt32();
            frame.RectTransform.AbsoluteOffset = new Point(2, 1);
            var shot = rpc.Call("capture_screenshot", new { nodeId });
            pump(shot);
            var meta = JsonSerializer.Deserialize<JsonElement>(shot.Result.GetProperty("content")[1].GetProperty("text").GetString()!);
            var bounds = frame.Rect; bounds.Inflate(8, 8);
            var clipped = Rectangle.Intersect(bounds, new Rectangle(0, 0, 32, 24));
            Check(meta.GetProperty("width").GetInt32() == clipped.Width && meta.GetProperty("height").GetInt32() == clipped.Height,
                "node screenshot uses live bounds, default padding and backbuffer clipping");
            frame.Visible = false; pump(rpc.Fails("capture_screenshot", new { nodeId }, "409"));
            frame.Visible = true; GUIMessageBox.MessageBoxes.Remove(frame);
            pump(rpc.Fails("capture_screenshot", new { nodeId }, "409"));
            pump(rpc.Fails("capture_screenshot", new { nodeId = int.MaxValue }, "404"));
        }
        finally { GUIMessageBox.MessageBoxes.Remove(frame); }

        const ushort entityId = 60533;
        pump(rpc.Fails("capture_screenshot", new { entityId }, "409"));
        var screen = (GameScreen)RuntimeHelpers.GetUninitializedObject(typeof(GameScreen));
        var camera = (Camera)RuntimeHelpers.GetUninitializedObject(typeof(Camera));
        camera.AutoUpdateToScreenResolution = false;
        camera.MinZoom = 0.1f; camera.MaxZoom = 2; camera.SetResolution(new Point(320, 240));
        camera.Position = new Vector2(-30, 20); camera.Zoom = 1; camera.UpdateTransform(false, false);
        camera.Position = Vector2.One; camera.Zoom = 1.5f;
        camera.UpdateTransform(true, false);
        var transform = camera.Transform;
        AccessTools.Field(typeof(GameScreen), "cam").SetValue(screen, camera);
        var session = (GameSession)RuntimeHelpers.GetUninitializedObject(typeof(GameSession));
        typeof(GameSession).GetProperty("IsRunning")!.SetValue(session, true);
        GameMain.GameSession = session;
        typeof(Screen).GetProperty(nameof(Screen.Selected))!.SetValue(null, screen);
        var entities = (Dictionary<ushort, Entity>)AccessTools.Field(typeof(Entity), "dictionary").GetValue(null)!;
        var hull = (Hull)RuntimeHelpers.GetUninitializedObject(typeof(Hull));
        AccessTools.Field(typeof(MapEntity), "rect").SetValue(hull, new Rectangle(780, 400, 40, 20));
        entities.Add(entityId, hull);
        try
        {
            pump(rpc.Value("pause_game", new { paused = true }));
            var shot = rpc.Call("capture_screenshot", new { entityId, zoom = 4 });
            pump(shot);
            Check(!shot.Result.GetProperty("isError").GetBoolean(), "focused screenshot returns PNG while paused");
            pump(rpc.Fails("capture_screenshot", new { entityId, zoom = 4, save_path = existingPath }, "exist"));
            interruptDraw();
            pump(rpc.Fails("capture_screenshot", new { entityId, zoom = 4 }, "draw fixture interrupted"));
            Check(screen.Cam == camera && camera.Position == Vector2.One && camera.Zoom == 1.5f && camera.Transform == transform &&
                camera.MaxZoom == 2 && GameMain.GameSession.RoundDuration == 0, "original camera and paused simulation restored after success, capture failure and interrupted draw");
            typeof(Entity).GetProperty("Removed")!.SetValue(hull, true);
            pump(rpc.Fails("capture_screenshot", new { entityId }, "404"));
            pump(rpc.Value("pause_game", new { paused = false }));
        }
        finally { entities.Remove(entityId); PhaseTwo.RestoreMenu(); }
    }

    private static async Task Online(HostClient rpc, int port, string dummy)
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        foreach (string header in new[] { "Origin", "Host" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
            request.Headers.TryAddWithoutValidation(header, "example.invalid");
            using var response = await http.SendAsync(request);
            Check(response.StatusCode == HttpStatusCode.Forbidden, "rejected " + header);
        }
        var mods = await rpc.Value("list_mods");
        Check(mods.GetProperty("packages").GetArrayLength() == 3 && mods.GetProperty("plugins").GetArrayLength() == 2, "enabled package order and loaded plugins");
        var patches = await rpc.Value("list_harmony_patches", new { query = "GameMain." });
        Check(patches.EnumerateArray().Any(p => p.GetProperty("method").GetString()!.Contains("Draw(") && p.GetProperty("postfix").GetArrayLength() > 0), "Draw Harmony owner");
        var logs = await rpc.Value("get_console_logs");
        long since = logs.GetProperty("seq").GetInt64();
        var native = typeof(GameMain).Assembly.GetType("Barotrauma.DebugConsole")!;
        var message = native.GetMethod("NewMessage", BindingFlags.NonPublic | BindingFlags.Static, [typeof(string), typeof(Color), typeof(bool), typeof(bool)])!;
        message.Invoke(null, ["red fixture", Color.Red, false, true]);
        message.Invoke(null, ["yellow fixture", Color.Yellow, false, false]);
        message.Invoke(null, ["yellow other", Color.Yellow, false, false]);
        message.Invoke(null, ["yellow fixture two", Color.Yellow, false, false]);
        for (int i = 0; i < 620; i++) message.Invoke(null, ["info flood " + i, Color.White, false, false]);
        var all = await rpc.Value("get_console_logs", new { since, query = "red fixture" });
        Check(all.GetProperty("truncated").GetBoolean() && all.GetProperty("entries").GetArrayLength() == 0, "info flood evicts old entries from the full ring");
        var red = await rpc.Value("get_console_logs", new { since, level = "error", query = "FIXTURE" });
        var firstPage = await rpc.Value("get_console_logs", new { since, level = "warning", query = "FiXtUrE", limit = 1 });
        var yellow = await rpc.Value("get_console_logs", new { since = firstPage.GetProperty("seq"), level = "warning", query = "FIXTURE", limit = 1 });
        Check(firstPage.GetProperty("more").GetBoolean() && !firstPage.GetProperty("truncated").GetBoolean() &&
            firstPage.GetProperty("entries")[0].GetProperty("text").ValueEquals("yellow fixture") &&
            firstPage.GetProperty("seq").GetInt64() == firstPage.GetProperty("entries")[0].GetProperty("seq").GetInt64() &&
            !yellow.GetProperty("more").GetBoolean() && yellow.GetProperty("seq").GetInt64() == all.GetProperty("seq").GetInt64(),
            "reserved warning ring survives 620 info lines, filters and paginates on the global sequence");
        Check(red.GetProperty("entries").GetArrayLength() == 1 && red.GetProperty("entries")[0].GetProperty("text").ValueEquals("red fixture") &&
            yellow.GetProperty("entries")[0].GetProperty("text").ValueEquals("yellow fixture two"), "native console capture, severity and cursor");
        var later = await rpc.Value("get_console_logs", new { since = yellow.GetProperty("seq") });
        Check(later.GetProperty("entries").GetArrayLength() == 0, "incremental log cursor excludes prior entries");
        for (int i = 0; i < 256; i++) message.Invoke(null, ["warning flood " + i, Color.Yellow, false, false]);
        var evicted = await rpc.Value("get_console_logs", new { since, level = "error", query = "red fixture" });
        Check(evicted.GetProperty("truncated").GetBoolean() && evicted.GetProperty("entries").GetArrayLength() == 0,
            "reserved ring reports severity eviction after 256 newer diagnostics");
        var talent = await rpc.Value("inspect_prefab", new { category = "talent", identifier = "smoketalent" });
        Check(talent[0].GetProperty("package").ValueEquals("Dummy") && talent[0].GetProperty("path").GetString()!.EndsWith("Talent.xml"), "effective native prefab and source");
        Check((await rpc.Value("inspect_entity", new { query = "missing" })).GetArrayLength() == 0, "empty entity search");
        await rpc.Fails("inspect_entity", new { id = 60000 }, "not found");
        Check((await rpc.Value("inspect_ui", new { max_depth = 0, max_nodes = 1 })).GetProperty("nodes").GetArrayLength() == 0, "headless UI bounds");
        await rpc.Fails("inspect_ui", new { max_nodes = 0 }, "max_nodes");
        var frame = new GUIFrame(new RectTransform(new Point(100, 100), isFixedSize: true), style: null);
        _ = new GUIFrame(new RectTransform(new Point(150, 20), frame.RectTransform, isFixedSize: true), style: null);
        _ = new GUIFrame(new RectTransform(new Point(10, 10), frame.RectTransform, isFixedSize: true), style: null) { Visible = false };
        GUIMessageBox.MessageBoxes.Add(frame);
        try
        {
            var tree = (await rpc.Value("inspect_ui", new { query = "GUIFrame" })).GetProperty("nodes");
            Check(tree.GetArrayLength() == 2 && tree[1].GetProperty("rect").GetProperty("w").GetInt32() == 150 &&
                tree[1].GetProperty("overflowsParent").GetBoolean(), "real GUIFrame tree detects overflow and excludes hidden control");
            var hidden = (await rpc.Value("inspect_ui", new { only_visible = false })).GetProperty("nodes");
            Check(hidden.GetArrayLength() == 3 && !hidden[2].GetProperty("visible").GetBoolean(), "optional hidden controls");
        }
        finally { GUIMessageBox.MessageBoxes.Remove(frame); }
        await rpc.Fails("plugin_unload", new { mod = "BarotraumaMCP" }, "itself");
        await rpc.Fails("reload_mod", new { mod = "BarotraumaMCP", fallback_restart = true }, "itself");
        var src = Path.Combine(dummy, "Dummy.cs");
        File.WriteAllText(src, File.ReadAllText(src).Replace("v1", "v2"));
        await rpc.Fails("reload_mod", new { mod = "Dummy" }, "Confirm the updated plugin");
        // Only the test fixture grants approval, inside the scratch game's own registry.
        ContentPackageManager.ApproveContentPackages([Package(dummy)]);
        await rpc.Value("plugin_load", new { mod = "Dummy" });
        var reload = await rpc.Value("reload_mod", new { mod = "Dummy", build = true });
        Check(reload.GetProperty("unloaded").GetProperty("contextCollected").GetBoolean() &&
            reload.GetProperty("build").GetProperty("exitCode").GetInt32() == 0 && reload.GetProperty("loaded").GetProperty("diagnostics").ToString().Contains("dummy-v2") &&
            File.ReadAllText("dummy-state") == "ready-v2" && File.ReadAllText("dummy-events") == "init-v1 unload-v1 init-v2 unload-v2 init-v2 ", "real unload / GC / rebuild / reload / v2 callback and warning");
        string working = File.ReadAllText(src);
        File.AppendAllText(src, "\ninvalid C#");
        var failed = await rpc.Call("reload_mod", new { mod = "Dummy", fallback_restart = true });
        var details = JsonSerializer.Deserialize<JsonElement>(failed.GetProperty("content")[0].GetProperty("text").GetString()!);
        Check(failed.GetProperty("isError").GetBoolean() && details.GetProperty("build").GetProperty("exitCode").GetInt32() != 0 &&
            details.GetProperty("restored").GetProperty("loaded").GetBoolean(), "failed rebuild reports compiler error and restores prior working DLL");
        await UnloadChecks.Run(rpc);
        File.WriteAllText(src, working.Replace("File.WriteAllText(\"dummy-state\", \"ready-v2\");",
            "if (File.Exists(\"dummy-state\")) throw new System.Exception(\"fixture load failure\");"));
        await rpc.Fails("reload_mod", new { mod = "Dummy" }, "Confirm the updated plugin");
        ContentPackageManager.ApproveContentPackages([Package(dummy)]);
        await rpc.Fails("plugin_load", new { mod = "Dummy" }, "OnContentLoaded failed");
        Check(!(await rpc.Value("list_mods")).GetProperty("plugins").EnumerateArray().Any(p => p.GetProperty("package").ValueEquals("Dummy")),
            "failed initialization removed partially loaded plugin");
    }
}
