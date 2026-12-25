using Avalonia;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.App;

internal static class Program
{
    private static readonly SecretRedactor FallbackRedactor = new();
    private static readonly Lock CrashLogLock = new();

    public static SingleInstanceGuard? InstanceGuard { get; private set; }

    // Dapat diisi oleh startup/App agar secret kustom yang terdaftar juga ikut teredaksi di crash.log
    internal static SecretRedactor? ActiveRedactor { get; set; }

    [STAThread]
    public static void Main(string[] args)
    {
        var paths = new PortablePaths();
        paths.EnsureDirectories();

        // Pasang global exception hooks sedini mungkin agar crash tak terduga selalu teredaksi sebelum dicatat
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var source = e.IsTerminating
                ? "AppDomain.UnhandledException (Terminating)"
                : "AppDomain.UnhandledException";
            WriteRedactedCrashLog(paths, source, e.ExceptionObject);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            e.SetObserved();
            WriteRedactedCrashLog(paths, "TaskScheduler.UnobservedTaskException", e.Exception);
        };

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
            WriteRedactedCrashLog(paths, "Main.UI", ex);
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

    internal static string RedactText(string? text)
        => (ActiveRedactor ?? FallbackRedactor).Redact(text);

    internal static void WriteRedactedCrashLog(PortablePaths paths, string source, object? exceptionOrObject)
    {
        try
        {
            Directory.CreateDirectory(paths.LogsDirectory);
            var rawDetails = exceptionOrObject switch
            {
                Exception ex => ex.ToString(),
                not null => exceptionOrObject.ToString() ?? "Unknown unhandled exception",
                _ => "Unknown unhandled exception"
            };
            var safeDetails = RedactText(rawDetails);
            var crashLog = Path.Combine(paths.LogsDirectory, "crash.log");
            var entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] [{source}] {safeDetails}{Environment.NewLine}{Environment.NewLine}";
            lock (CrashLogLock)
            {
                File.AppendAllText(crashLog, entry);
            }
        }
        catch
        {
            // Jangan lempar exception baru dari handler pencatat crash
        }
    }

    private static void RunMcpBridgeMode(string[] args, PortablePaths paths)
    {
        try
        {
            string? approvalPipe = null;
            for (var i = 1; i < args.Length; i++)
            {
                if (args[i].Equals("--approval-pipe", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    approvalPipe = args[++i];
                }
            }

            var redactor = new SecretRedactor();
            ActiveRedactor = redactor;

            var approvalAuthToken = Environment.GetEnvironmentVariable(ConnectorApprovalPipeServer.AuthTokenEnvVar);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            using var store = new WorkspaceStore(paths, redactor);
            var manager = new ConnectorManagerService(http, store);
            using var server = new ConnectorMcpBridgeServer(
                manager,
                approvalPipeName: approvalPipe,
                approvalAuthToken: approvalAuthToken);
            server.RunAsync(Console.In, Console.Out).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            WriteRedactedCrashLog(paths, "McpBridge", ex);
            try
            {
                Console.Error.WriteLine($"[KryonDesk MCP Bridge] Fatal error: {RedactText(ex.Message)}");
            }
            catch { }
            Environment.ExitCode = 1;
        }
    }
}
