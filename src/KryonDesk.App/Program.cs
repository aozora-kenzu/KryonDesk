using Avalonia;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.App;

internal static class Program
{
    public static SingleInstanceGuard? InstanceGuard { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        var paths = new PortablePaths();
        paths.EnsureDirectories();

        // Mode headless MCP Stdio bridge untuk Antigravity CLI (agy) & GitHub Copilot CLI (tanpa SingleInstanceGuard / GUI)
        if (args.Length > 0 && args[0].Equals("--mcp-bridge", StringComparison.OrdinalIgnoreCase))
        {
            RunMcpBridgeMode(args, paths);
            return;
        }

        InstanceGuard = new SingleInstanceGuard(paths.AppDirectory);
        if (!InstanceGuard.IsPrimaryInstance)
        {
            InstanceGuard.NotifyExistingInstance();
            InstanceGuard.Dispose();
            return;
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            try
            {
                var crashLog = Path.Combine(paths.LogsDirectory, "crash.log");
                File.AppendAllText(crashLog, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] {ex}{Environment.NewLine}{Environment.NewLine}");
            }
            catch { }
            throw;
        }
        finally
        {
            InstanceGuard?.Dispose();
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    private static void RunMcpBridgeMode(string[] args, PortablePaths paths)
    {
        string? approvalPipe = null;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i].Equals("--approval-pipe", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                approvalPipe = args[++i];
            }
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        using var store = new WorkspaceStore(paths, new SecretRedactor());
        var manager = new ConnectorManagerService(http, store);
        var server = new ConnectorMcpBridgeServer(manager, approvalPipeName: approvalPipe);
        server.RunAsync(Console.In, Console.Out).GetAwaiter().GetResult();
    }
}
