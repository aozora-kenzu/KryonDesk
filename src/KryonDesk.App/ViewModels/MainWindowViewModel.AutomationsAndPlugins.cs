using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Agy;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Copilot;
using KryonDesk.Core.Git;
using KryonDesk.Core.Mcp;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // ==================== Automations Commands ====================

    public IReadOnlyList<AutomationTask> GetAutomationsSnapshot()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return [.. _automations];
        }

        return Dispatcher.UIThread.InvokeAsync(() => (IReadOnlyList<AutomationTask>)[.. _automations])
            .GetAwaiter()
            .GetResult();
    }

    [RelayCommand]
    private void AddAutomation()
    {
        if (string.IsNullOrWhiteSpace(AutoName) || string.IsNullOrWhiteSpace(AutoPrompt))
        {
            ShowToast("Automation name and prompt are required.", "warn");
            return;
        }
        var cron = AutoCronExpression.Trim();
        if (!string.IsNullOrEmpty(cron) &&
            !KryonDesk.Core.Automations.AutomationSchedulerService.TryParseCron(cron, out _, out var cronErr))
        {
            ShowToast($"Invalid cron expression: {cronErr}", "warn");
            return;
        }

        if (AutoNotificationKind == AutomationNotificationKind.Telegram &&
            !KryonDesk.Core.Automations.ExternalWebhookNotifier.ValidateTelegramConfig(AutoTelegramBotToken, AutoTelegramChatId, out var tgErr))
        {
            ShowToast(tgErr, "warn");
            return;
        }
        if (AutoNotificationKind is AutomationNotificationKind.Discord or AutomationNotificationKind.CustomWebhook &&
            !KryonDesk.Core.Automations.ExternalWebhookNotifier.ValidateHttpsWebhookUrl(AutoWebhookUrl, out _, out var urlErr))
        {
            ShowToast(urlErr, "warn");
            return;
        }

        var task = new AutomationTask
        {
            Name = AutoName.Trim(),
            IntervalMinutes = Math.Max(1, AutoIntervalMinutes),
            CronExpression = cron,
            ScheduleExpression = !string.IsNullOrEmpty(cron)
                ? $"Cron: {cron}"
                : $"Every {Math.Max(1, AutoIntervalMinutes)} min",
            Prompt = AutoPrompt.Trim(),
            ProjectId = SelectedProject?.Id,
            ProviderId = SelectedProvider?.Id,
            ModelId = SelectedModel?.Id,
            PermissionMode = SelectedPermissionMode,
            NotificationKind = AutoNotificationKind,
            WebhookUrl = AutoNotificationKind is AutomationNotificationKind.Discord or AutomationNotificationKind.CustomWebhook
                ? AutoWebhookUrl.Trim()
                : string.Empty,
            TelegramBotToken = AutoNotificationKind == AutomationNotificationKind.Telegram
                ? AutoTelegramBotToken.Trim()
                : string.Empty,
            TelegramChatId = AutoNotificationKind == AutomationNotificationKind.Telegram
                ? AutoTelegramChatId.Trim()
                : string.Empty,
            NotifyOnFailureOnly = AutoNotifyOnFailureOnly,
            Enabled = true
        };
        _automations.Add(task);
        _store.SaveAutomations(_automations);
        AutoName = AutoPrompt = AutoCronExpression = AutoWebhookUrl = AutoTelegramBotToken = AutoTelegramChatId = string.Empty;
        AutoNotificationKind = AutomationNotificationKind.None;
        AutoNotifyOnFailureOnly = false;
        AutoIntervalMinutes = 60;
        ReloadAuxCollections();
        SelectedAutomation = task;
        ShowToast($"Created automation '{task.Name}'.", "success");
    }

    [RelayCommand]
    private async Task TestDraftAutomationNotificationAsync()
    {
        if (AutoNotificationKind == AutomationNotificationKind.None)
        {
            ShowToast("Select a notification channel first.", "warn");
            return;
        }

        var draft = new AutomationTask
        {
            Name = string.IsNullOrWhiteSpace(AutoName) ? "Test Automation" : AutoName.Trim(),
            NotificationKind = AutoNotificationKind,
            WebhookUrl = AutoWebhookUrl.Trim(),
            TelegramBotToken = AutoTelegramBotToken.Trim(),
            TelegramChatId = AutoTelegramChatId.Trim(),
            NotifyOnFailureOnly = false
        };
        var sampleLog = new AutomationRunLog
        {
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1.2),
            FinishedAt = DateTimeOffset.UtcNow,
            Succeeded = true,
            Summary = "Test notification from KryonDesk Automations."
        };
        var (sent, status) = await KryonDesk.Core.Automations.ExternalWebhookNotifier.SendAsync(SharedHttpClientFactory.Shared, draft, sampleLog);
        ShowToast(status, sent ? "success" : "warn");
    }

    [RelayCommand]
    private async Task TestTaskNotificationAsync(AutomationTask task)
    {
        if (task.NotificationKind == AutomationNotificationKind.None)
        {
            ShowToast("No external notification configured on this task.", "info");
            return;
        }
        var sampleLog = new AutomationRunLog
        {
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1.0),
            FinishedAt = DateTimeOffset.UtcNow,
            Succeeded = true,
            Summary = "Test notification triggered manually from KryonDesk."
        };
        var clone = new AutomationTask
        {
            Name = task.Name,
            NotificationKind = task.NotificationKind,
            WebhookUrl = task.WebhookUrl,
            TelegramBotToken = task.TelegramBotToken,
            TelegramChatId = task.TelegramChatId,
            NotifyOnFailureOnly = false
        };
        var (sent, status) = await KryonDesk.Core.Automations.ExternalWebhookNotifier.SendAsync(SharedHttpClientFactory.Shared, clone, sampleLog);
        ShowToast($"{task.Name}: {status}", sent ? "success" : "warn");
    }

    [RelayCommand]
    private void ClearAutomationHistory(AutomationTask task)
    {
        task.RunLogs.Clear();
        _store.SaveAutomations(_automations);
        ReloadAuxCollections();
        ShowToast($"Cleared run history for '{task.Name}'.", "info");
    }

    [RelayCommand]
    private void ToggleAutomation(AutomationTask task)
    {
        task.Enabled = !task.Enabled;
        _store.SaveAutomations(_automations);
        OnPropertyChanged(nameof(EnabledAutomationsCount));
    }

    [RelayCommand]
    private void DeleteAutomation(AutomationTask task)
    {
        _automations.Remove(task);
        _store.SaveAutomations(_automations);
        if (SelectedAutomation?.Id == task.Id) SelectedAutomation = null;
        ReloadAuxCollections();
    }

    [RelayCommand]
    private Task RunAutomationNowAsync(AutomationTask task) => RunAutomationBackgroundAsync(task, CancellationToken.None);

    public async Task RunAutomationBackgroundAsync(AutomationTask task, CancellationToken ct)
    {
        // Ambil snapshot seluruh koleksi UI di UI thread agar tidak memicu InvalidOperationException lintas thread
        var snapshot = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var provider = _providers.FirstOrDefault(p => p.Id == task.ProviderId) ?? SelectedProvider;
            var modelId = task.ModelId ?? provider?.DefaultModel;
            var proj = task.ProjectId is null ? null : _projects.FirstOrDefault(p => p.Id == task.ProjectId);
            return (
                Provider: provider,
                ModelId: modelId,
                ProjectId: proj?.Id,
                ProjectName: proj?.Name,
                WorkspaceRoot: proj?.LocalPath ?? string.Empty,
                EnabledPlugins: (List<McpPluginConfig>)[.. _plugins.Where(p => p.Enabled)],
                EnabledConnectors: GetActiveConnectorsSnapshot()
            );
        });

        if (snapshot.Provider is null || string.IsNullOrWhiteSpace(snapshot.ModelId))
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                task.LastStatus = "Skipped (no provider/model)";
                task.LastRunAt = DateTimeOffset.UtcNow;
                _store.SaveAutomations(_automations);
                ReloadAuxCollections();
            });
            return;
        }

        var logEntry = new AutomationRunLog { StartedAt = DateTimeOffset.UtcNow };
        var status = string.Empty;
        try
        {
            var msg = await _orchestrator.RunTurnAsync(new AgentRunContext
            {
                Provider = snapshot.Provider,
                ModelId = snapshot.ModelId,
                ProjectId = snapshot.ProjectId,
                ProjectName = snapshot.ProjectName,
                History = [new ChatMessage { Role = "user", Content = task.Prompt }],
                WorkspaceRoot = snapshot.WorkspaceRoot,
                PermissionMode = task.PermissionMode,
                EnabledPlugins = snapshot.EnabledPlugins,
                EnabledConnectors = snapshot.EnabledConnectors,
                MaxSteps = 8
            }, ct);
            logEntry.Succeeded = true;
            logEntry.Summary = msg.Content.Length > 240 ? msg.Content[..240] + "..." : msg.Content;
            status = "Succeeded";
        }
        catch (Exception ex)
        {
            logEntry.Succeeded = false;
            logEntry.Summary = ex.Message;
            status = $"Failed: {ex.Message}";
        }
        finally
        {
            logEntry.FinishedAt = DateTimeOffset.UtcNow;
            if (task.NotificationKind != AutomationNotificationKind.None)
            {
                var (_, deliveryStatus) = await KryonDesk.Core.Automations.ExternalWebhookNotifier.SendAsync(
                    SharedHttpClientFactory.Shared,
                    task,
                    logEntry,
                    ct);
                logEntry.NotificationStatus = deliveryStatus;
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                task.LastStatus = status;
                task.LastRunAt = logEntry.FinishedAt;
                task.RunLogs.Insert(0, logEntry);
                if (task.RunLogs.Count > 20) task.RunLogs.RemoveAt(task.RunLogs.Count - 1);
                _store.SaveAutomations(_automations);
                ReloadAuxCollections();
                RefreshUsageSummary();
                ShowToast($"Automation '{task.Name}': {task.LastStatus}", logEntry.Succeeded ? "success" : "error");
            });
            DesktopNotificationRequested?.Invoke(
                $"Automation: {task.Name}",
                status,
                DesktopNotificationKind.AutomationCompleted,
                false);
        }
    }

    // ==================== Plugins (MCP) Commands ====================

    [RelayCommand]
    private void AddPlugin()
    {
        if (string.IsNullOrWhiteSpace(PluginName))
        {
            ShowToast("Plugin name is required.", "warn");
            return;
        }
        var transport = !string.IsNullOrWhiteSpace(PluginUrl) && string.IsNullOrWhiteSpace(PluginCommand)
            ? McpTransport.Http
            : PluginTransport;
        var plugin = new McpPluginConfig
        {
            Name = PluginName.Trim(),
            Description = PluginDesc.Trim(),
            Transport = transport,
            Command = PluginCommand.Trim(),
            Arguments = PluginArgs.Trim(),
            EndpointUrl = PluginUrl.Trim(),
            Enabled = true
        };
        _plugins.Add(plugin);
        _store.SavePlugins(_plugins);
        PluginName = PluginDesc = PluginCommand = PluginArgs = PluginUrl = string.Empty;
        ReloadAuxCollections();
        SelectedPlugin = plugin;
        ShowToast($"Added plugin '{plugin.Name}'.", "success");
    }

    [RelayCommand]
    private async Task TestPluginAsync(McpPluginConfig plugin)
    {
        plugin.LastStatus = "Testing...";
        try
        {
            var (ok, tools, status) = await _mcp.DiscoverToolsAsync(plugin);
            plugin.DiscoveredTools = tools;
            plugin.LastStatus = status;
            _store.SavePlugins(_plugins);
            ReloadAuxCollections();
            ShowToast($"{plugin.Name}: {status}", ok ? "success" : "error");
        }
        catch (Exception ex)
        {
            _log.Error("MCP", $"Plugin discovery failed for '{plugin.Name}'", ex);
            plugin.LastStatus = $"Error: {ex.Message}";
            _store.SavePlugins(_plugins);
            ReloadAuxCollections();
            ShowToast($"{plugin.Name}: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private void TogglePlugin(McpPluginConfig plugin)
    {
        plugin.Enabled = !plugin.Enabled;
        _store.SavePlugins(_plugins);
        OnPropertyChanged(nameof(EnabledPluginsCount));
    }

    [RelayCommand]
    private void DeletePlugin(McpPluginConfig plugin)
    {
        _plugins.Remove(plugin);
        _store.SavePlugins(_plugins);
        if (SelectedPlugin?.Id == plugin.Id) SelectedPlugin = null;
        ReloadAuxCollections();
    }

    // ==================== Updater ====================

    [RelayCommand]
    private async Task CheckForUpdatesAsync(bool silentIfUpToDate = false)
    {
        if (IsCheckingUpdate) return;
        IsCheckingUpdate = true;
        UpdateStatusText = "Checking GitHub Releases...";
        try
        {
            var info = await _updater.CheckForUpdatesAsync();
            _lastUpdateInfo = info;
            LatestVersionText = info.LatestVersion;
            IsUpdateAvailable = info.IsUpdateAvailable;
            UpdateStatusText = info.IsUpdateAvailable
                ? $"Update available: v{info.LatestVersion}"
                : $"You are on the latest version (v{AppVersion}).";

            if (info.IsUpdateAvailable || !silentIfUpToDate)
            {
                ShowToast(UpdateStatusText, info.IsUpdateAvailable ? "success" : "info");
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Check failed: {ex.Message}";
            if (!silentIfUpToDate) ShowToast(UpdateStatusText, "warn");
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    [RelayCommand]
    private async Task InstallUpdateAndRestartAsync()
    {
        if (_lastUpdateInfo is null || !_lastUpdateInfo.IsUpdateAvailable || IsInstallingUpdate) return;
        IsInstallingUpdate = true;
        try
        {
            var progress = new Progress<string>(msg => Dispatcher.UIThread.Post(() => UpdateStatusText = msg));
            var (ok, message, scriptPath) = await _updater.DownloadAndPrepareUpdateAsync(_lastUpdateInfo, progress);
            if (!ok || scriptPath is null)
            {
                UpdateStatusText = message;
                ShowToast(message, "error");
                return;
            }

            Program.InstanceGuard?.ReleaseForRestart();
            GitHubUpdateService.LaunchUpdaterScript(scriptPath);
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Update failed: {ex.Message}";
            ShowToast(UpdateStatusText, "error");
        }
        finally
        {
            IsInstallingUpdate = false;
        }
    }

    // ==================== Modal Confirmation & Toasts ====================

    public void AskConfirm(string title, string message, Action onConfirm)
    {
        ConfirmTitle = title;
        ConfirmMessage = message;
        _confirmAction = onConfirm;
        IsConfirmOpen = true;
    }

    [RelayCommand]
    private void ExecuteConfirm()
    {
        IsConfirmOpen = false;
        var act = _confirmAction;
        _confirmAction = null;
        act?.Invoke();
    }

    [RelayCommand]
    private void CancelConfirm()
    {
        IsConfirmOpen = false;
        _confirmAction = null;
    }

    public void ShowToast(string message, string kind = "info")
    {
        var toast = new ToastItem { Message = message, Kind = kind };
        Toasts.Add(toast);
        FireAndForget(AutoDismissToastAsync(toast), nameof(ShowToast));
    }

    private async Task AutoDismissToastAsync(ToastItem toast)
    {
        await Task.Delay(3800);
        await Dispatcher.UIThread.InvokeAsync(() => Toasts.Remove(toast));
    }

    [RelayCommand]
    private void DismissToast(ToastItem toast) => Toasts.Remove(toast);

    [RelayCommand]
    private void ClearLiveLogs()
    {
        _log.ClearBuffer();
        LiveLogs.Clear();
    }

}
