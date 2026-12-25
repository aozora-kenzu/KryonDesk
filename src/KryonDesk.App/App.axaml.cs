using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using KryonDesk.App.Services;
using KryonDesk.App.ViewModels;
using KryonDesk.App.Views;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Agy;
using KryonDesk.Core.Automations;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Copilot;
using KryonDesk.Core.Git;
using KryonDesk.Core.Mcp;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.App;

public sealed class App : Application
{
    private HttpClient? _httpClient;
    private AutomationSchedulerService? _scheduler;
    private WindowsNotificationService? _notifications;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var paths = new PortablePaths();
            GitHubUpdateService.CleanupLeftoverBackups(Environment.ProcessPath, paths.UpdatesDirectory);
            var redactor = new SecretRedactor();
            var log = new AppLogService(paths, redactor);
            var store = new WorkspaceStore(paths, redactor);
            var windowStateService = new WindowStateService(paths);

            _httpClient = new HttpClient(new ResilientHttpHandler(new HttpClientHandler(), log)) { Timeout = TimeSpan.FromMinutes(5) };
            var copilotBinary = new CopilotCliBinaryService(paths, log, _httpClient);
            var copilotQuota = new CopilotQuotaService(_httpClient, log);
            var copilotAcp = new CopilotAcpClient(paths, copilotBinary, redactor, log);

            var agyBinary = new AgyCliBinaryService(paths, log, _httpClient);
            var agyUsage = new AgyUsageService(agyBinary, log);
            var agyAcp = new AgyAcpClient(paths, agyBinary, redactor, log);

            var router = new ProviderRouter(_httpClient, store, log, copilotBinary, copilotQuota, copilotAcp, agyBinary, agyUsage, agyAcp);
            var sshPool = new SshSessionPool();
            var tools = new WorkspaceTools(redactor, sshPool);
            var terminal = new InteractiveTerminalService(redactor);
            var mcp = new McpClientService(_httpClient, log);
            var connectorManager = new ConnectorManagerService(_httpClient, store);
            var orchestrator = new AgentOrchestrator(router, tools, mcp, log, copilotAcp, agyAcp, connectorManager);
            var git = new GitService();
            var updater = new GitHubUpdateService(_httpClient, paths, log);

            var mainVm = new MainWindowViewModel(store, log, router, orchestrator, git, mcp, updater, windowStateService, copilotBinary, copilotQuota, agyBinary, agyUsage, connectorManager, terminal, sshPool);
            var mainWindow = new MainWindow { DataContext = mainVm };
            desktop.MainWindow = mainWindow;

            _notifications = new WindowsNotificationService(paths.DataDirectory);
            _notifications.Register(() =>
                Dispatcher.UIThread.Post(() => WindowsNotificationService.ForceBringToForeground(mainWindow)));
            mainVm.DesktopNotificationRequested = (title, body, kind, forceTest) =>
                _notifications?.Notify(mainWindow, mainVm.CurrentSettings, title, body, kind, forceTest);
            mainVm.PreviewNotificationSoundRequested = () =>
                _notifications?.PreviewSound(mainVm.CurrentSettings);

            _scheduler = new AutomationSchedulerService(
                () => mainVm.GetAutomationsSnapshot(),
                (task, ct) => mainVm.RunAutomationBackgroundAsync(task, ct));
            _scheduler.Start();

            if (Program.InstanceGuard is not null)
            {
                Program.InstanceGuard.ActivateRequested += () =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (mainWindow.WindowState == Avalonia.Controls.WindowState.Minimized)
                        {
                            mainWindow.WindowState = Avalonia.Controls.WindowState.Normal;
                        }
                        mainWindow.Show();
                        mainWindow.Activate();
                        mainWindow.Topmost = true;
                        mainWindow.Topmost = false;
                        mainVm.ShowToast("KryonDesk is already running. Focused existing window.", "info");
                    });
                };
                Program.InstanceGuard.StartListening();
            }

            desktop.Exit += (_, _) =>
            {
                _scheduler?.Dispose();

                // Hentikan generasi aktif dan lepaskan langganan VM sebelum mem-dispose store & HttpClient
                try
                {
                    mainVm.StopGenerationCommand.Execute(null);
                }
                catch (Exception ex)
                {
                    log.Error("App", $"Failed to stop active generation on exit: {ex.Message}");
                }

                try
                {
                    mainVm.Dispose();
                }
                catch (Exception ex)
                {
                    log.Error("App", $"Failed to dispose MainWindowViewModel on exit: {ex.Message}");
                }

                _notifications?.Dispose();
                terminal.Dispose();
                mcp.Dispose();
                sshPool.Dispose();
                tools.Dispose();
                store.Dispose();
                _httpClient?.Dispose();
                log.Info("App", "KryonDesk exited cleanly.");
            };

            log.Info("App", $"KryonDesk v{GitHubUpdateService.CurrentVersion} started (portable data: {paths.DataDirectory}).");
        }

        base.OnFrameworkInitializationCompleted();
    }
}
