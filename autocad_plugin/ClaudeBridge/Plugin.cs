using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using Autodesk.AutoCAD.Runtime;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: ExtensionApplication(typeof(ClaudeBridge.Plugin))]
[assembly: CommandClass(typeof(ClaudeBridge.BridgeCommands))]

namespace ClaudeBridge;

/// <summary>Settings, read from environment variables when AutoCAD starts.</summary>
internal static class Config
{
    public static int Port => Int("AUTOCAD_MCP_PORT", 53003);
    /// <summary>How long a request waits for AutoCAD to become idle (no active command) before failing.</summary>
    public static TimeSpan BusyTimeout => TimeSpan.FromSeconds(Int("AUTOCAD_MCP_BUSY_TIMEOUT", 30));
    public static bool AllowCSharp => Environment.GetEnvironmentVariable("AUTOCAD_MCP_ALLOW_CSHARP") != "0";
    public static bool AllowLisp => Environment.GetEnvironmentVariable("AUTOCAD_MCP_ALLOW_LISP") != "0";

    static int Int(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;
}

/// <summary>Loaded at AutoCAD startup by the .bundle autoloader; starts the localhost listener.</summary>
public sealed class Plugin : IExtensionApplication
{
    internal static MainThread? Main;
    internal static BridgeServer? Server;
    internal static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeBridge", "bridge.log");

    public void Initialize()
    {
        try
        {
            AssemblyLoadContext.Default.Resolving += ResolveRoslyn;
            Main = new MainThread();  // must be created on AutoCAD's main thread
            StartServer();
        }
        catch (System.Exception ex)
        {
            Log("failed to start: " + ex);
        }
    }

    public void Terminate()
    {
        try { Server?.Stop(); } catch { /* AutoCAD is shutting down */ }
    }

    /// <summary>
    /// execute_csharp uses the Microsoft.CodeAnalysis 4.10 assemblies that ship with AutoCAD 2027
    /// (only CSharp.Scripting is in the bundle). Look in the AutoCAD folder, then next to this DLL.
    /// </summary>
    static Assembly? ResolveRoslyn(AssemblyLoadContext alc, AssemblyName name)
    {
        if (name.Name is null || !name.Name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)) return null;
        foreach (var dir in new[] { Path.GetDirectoryName(typeof(Autodesk.AutoCAD.DatabaseServices.Database).Assembly.Location),
                                    Path.GetDirectoryName(typeof(Plugin).Assembly.Location) })
        {
            var path = Path.Combine(dir ?? "", name.Name + ".dll");
            if (File.Exists(path)) return alc.LoadFromAssemblyPath(path);
        }
        return null;
    }

    internal static void StartServer()
    {
        if (Server is { Running: true }) return;
        Server = new BridgeServer(Config.Port, Main!);
        Server.Start();
        Log($"listening on 127.0.0.1:{Config.Port}");
    }

    internal static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { /* logging must never break AutoCAD */ }
        try { AcApp.DocumentManager.MdiActiveDocument?.Editor.WriteMessage($"\n[Claude bridge] {message}\n"); }
        catch { }
    }
}

/// <summary>Commands for the user: check, restart or stop the bridge without restarting AutoCAD.</summary>
public sealed class BridgeCommands
{
    [CommandMethod("CLAUDEBRIDGE")]
    public void Status()
    {
        var s = Plugin.Server;
        Plugin.Log(s is { Running: true }
            ? $"running on 127.0.0.1:{s.Port}, {s.Requests} requests served"
            : "stopped. Run CLAUDEBRIDGESTART to start it.");
    }

    [CommandMethod("CLAUDEBRIDGESTART")]
    public void Start()
    {
        try { Plugin.StartServer(); }
        catch (System.Exception ex) { Plugin.Log("failed to start: " + ex.Message); }
    }

    [CommandMethod("CLAUDEBRIDGESTOP")]
    public void Stop()
    {
        Plugin.Server?.Stop();
        Plugin.Log("stopped");
    }
}
