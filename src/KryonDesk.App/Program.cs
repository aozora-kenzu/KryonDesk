using Avalonia;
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
}
