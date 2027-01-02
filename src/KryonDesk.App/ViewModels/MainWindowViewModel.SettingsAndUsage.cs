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
    // ==================== Providers Settings Commands ====================

    private void PersistProviderEditor(ProviderEditorViewModel editor, bool showToast)
    {
        var p = editor.Config;
        p.Name = string.IsNullOrWhiteSpace(editor.Name) ? p.Kind.ToString() : editor.Name.Trim();
        p.Kind = editor.Kind;
        p.BaseUrl = editor.BaseUrl.Trim();
        p.OrganizationId = editor.OrganizationId.Trim();
        p.DefaultModel = editor.DefaultModel.Trim();
        p.Enabled = editor.Enabled;

        if (!string.IsNullOrWhiteSpace(editor.ApiKeyInput))
        {
            p.EncryptedApiKey = DpapiSecretStore.Encrypt(editor.ApiKeyInput.Trim());
            editor.ApiKeyInput = string.Empty;
        }

        _store.SaveProviders(_providers);
        editor.NotifyKeyUpdated();
        editor.StatusText = p.HasApiKey ? "Saved (DPAPI encrypted)" : "Saved";
        editor.StatusColorHex = "#34d399";
        // Jangan rebuild ProviderEditors agar instance yang terikat di UI tidak di-detach
        SyncAccountProviderToggleStates();
        RefreshAvailableModels();
        if (p.Kind == ProviderKind.GitHubModels && p.HasApiKey)
        {
            FireAndForget(RefreshCopilotQuotaAsync(force: true), nameof(RefreshCopilotQuotaAsync));
        }
        if (showToast)
        {
            ShowToast($"Saved provider '{p.Name}'.", "success");
        }
    }

    [RelayCommand]
    private void SaveProvider(ProviderEditorViewModel editor)
        => PersistProviderEditor(editor, showToast: true);

    [RelayCommand]
    private void ClearProviderKey(ProviderEditorViewModel editor)
    {
        editor.Config.EncryptedApiKey = string.Empty;
        editor.ApiKeyInput = string.Empty;
        _store.SaveProviders(_providers);
        editor.NotifyKeyUpdated();
        editor.StatusText = "Key cleared";
        editor.StatusColorHex = "#fbbf24";
        NotifyActiveAccountFooterChanged();
        ShowToast($"Cleared API key for '{editor.Name}'.", "info");
    }

    [RelayCommand]
    private async Task TestProviderAsync(ProviderEditorViewModel editor)
    {
        if (editor.IsBusy) return;
        PersistProviderEditor(editor, showToast: false);
        editor.IsBusy = true;
        editor.StatusText = "Testing...";
        editor.StatusColorHex = "#60a5fa";
        try
        {
            var (ok, msg) = await _router.TestConnectionAsync(editor.Config);
            editor.StatusText = msg;
            editor.StatusColorHex = ok ? "#34d399" : "#f87171";
            ShowToast($"{editor.Name}: {msg}", ok ? "success" : "error");
        }
        catch (Exception ex)
        {
            _log.Error("Providers", $"Connection test failed for '{editor.Name}'", ex);
            editor.StatusText = ex.Message;
            editor.StatusColorHex = "#f87171";
            ShowToast($"{editor.Name}: {ex.Message}", "error");
        }
        finally
        {
            editor.IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RefreshProviderModelsAsync(ProviderEditorViewModel editor)
    {
        if (editor.IsBusy) return;
        PersistProviderEditor(editor, showToast: false);
        editor.IsBusy = true;
        editor.StatusText = "Fetching models...";
        try
        {
            var models = await _router.RefreshModelsAsync(editor.Config);
            _store.SaveProviders(_providers);
            editor.NotifyKeyUpdated();
            editor.StatusText = $"Synced {models.Count} models";
            editor.StatusColorHex = "#34d399";
            RefreshAvailableModels();
            ShowToast($"Synced {models.Count} models from {editor.Name}.", "success");
        }
        catch (Exception ex)
        {
            editor.StatusText = ex.Message;
            editor.StatusColorHex = "#f87171";
            ShowToast($"Model sync failed: {ex.Message}", "error");
        }
        finally
        {
            editor.IsBusy = false;
        }
    }

    [RelayCommand]
    private void AddCustomProvider()
    {
        var p = new ProviderConfig
        {
            Id = $"custom-{Guid.NewGuid().ToString("N")[..6]}",
            Name = "Custom API",
            Kind = ProviderKind.CustomOpenAi,
            BaseUrl = "http://localhost:11434/v1",
            DefaultModel = "model-name",
            Enabled = true,
            CachedModels =
            [
                new ModelDescriptor
                {
                    Id = "model-name",
                    DisplayName = "Custom Model",
                    ProviderKind = ProviderKind.CustomOpenAi,
                    ContextWindow = 128_000,
                    SupportsTools = true
                }
            ]
        };
        _providers.Add(p);
        _store.SaveProviders(_providers);
        RebuildProviderCollections();
        ShowToast("Added new Custom OpenAI-compatible provider.", "success");
    }

    [RelayCommand]
    private void DeleteProvider(ProviderEditorViewModel editor)
    {
        AskConfirm("Delete Provider", $"Remove '{editor.Name}' and its stored API key?", () =>
        {
            _providers.Remove(editor.Config);
            _store.SaveProviders(_providers);
            RebuildProviderCollections();
            ShowToast($"Deleted '{editor.Name}'.", "info");
        });
    }

    // ==================== General Settings & Usage ====================

    [RelayCommand]
    private void SaveGeneralSettings()
    {
        var normalizedDisplayName = string.IsNullOrWhiteSpace(DisplayName) ? "AKZ" : DisplayName.Trim();
        var normalizedIde = string.IsNullOrWhiteSpace(PreferredIdeCommand) ? "zed" : PreferredIdeCommand.Trim();
        var clampedSteps = Math.Clamp(MaxAgentSteps, 1, 30);

        _settings.DisplayName = normalizedDisplayName;
        DisplayName = normalizedDisplayName;
        _settings.FontFamily = AppFontCatalog.NormalizeFamilyName(SelectedFontOption?.FamilyName);
        Services.AppFontManager.ApplyFont(_settings.FontFamily);
        _settings.ChatFontSize = AppFontCatalog.NormalizeChatFontSize(ChatFontSize);
        Services.AppFontManager.ApplyChatFontSize(_settings.ChatFontSize);
        _settings.IconColorMode = IconColorModeCatalog.Normalize(SelectedIconColorModeOption?.Mode ?? IconColorMode.Default);
        Services.AppIconThemeManager.ApplyMode(_settings.IconColorMode);
        // Sertakan CustomChatPresets agar ID preset custom tidak ter-reset menjadi "custom"
        _settings.ChatAppearance = ChatAppearanceCatalog.Normalize(_chatAppearance, _settings.CustomChatPresets);
        _chatAppearance = _settings.ChatAppearance.Clone();
        Services.AppChatAppearanceManager.Apply(_settings.ChatAppearance);
        _settings.PreferredIdeCommand = normalizedIde;
        PreferredIdeCommand = normalizedIde;
        _settings.ForceSmoothAnimations = ForceSmoothAnimations;
        Services.AppAnimationPolicy.ForceSmoothAnimations = ForceSmoothAnimations;
        _settings.ReducedMotion = ReducedMotion;
        _settings.AutoCheckUpdates = AutoCheckUpdates;
        _settings.AutoGenerateTitles = AutoGenerateTitles;
        _settings.EnableDesktopNotifications = EnableDesktopNotifications;
        _settings.EnableNotificationSound = EnableNotificationSound;
        _settings.NotifyOnlyWhenUnfocused = NotifyOnlyWhenUnfocused;
        _settings.NotificationSoundId = NotificationSoundCatalog.NormalizeId(SelectedNotificationSoundOption?.Id);
        _settings.NotificationVolume = Math.Clamp(NotificationVolume, 0, 100);
        _settings.CustomNotificationSoundFileName = CustomNotificationSoundFileName ?? string.Empty;
        _settings.MaxAgentSteps = clampedSteps;
        MaxAgentSteps = clampedSteps;
        _settings.SystemPromptOverride = SystemPromptOverride;
        _store.SaveSettings(_settings);
        OnPropertyChanged(nameof(GreetingText));
        ShowToast("Settings saved.", "success");
    }

    // Kembalikan input form Settings yang belum disimpan ketika modal ditutup agar runtime & disk selalu sinkron
    private void SyncFormFieldsFromSettings()
    {
        DisplayName = string.IsNullOrWhiteSpace(_settings.DisplayName) ? "AKZ" : _settings.DisplayName;
        PreferredIdeCommand = string.IsNullOrWhiteSpace(_settings.PreferredIdeCommand) ? "zed" : _settings.PreferredIdeCommand;
        MaxAgentSteps = Math.Clamp(_settings.MaxAgentSteps, 1, 30);
        SystemPromptOverride = _settings.SystemPromptOverride ?? string.Empty;
        AgyExecutablePath = _settings.AgyExecutablePath ?? string.Empty;
        AgyUseSandbox = _settings.AgyUseSandbox;
        AgyDisableTelemetry = _settings.AgyDisableTelemetry;
        MonthlyByokBudgetText = CurrencyCatalog.FormatEditableBudgetInput(
            _settings.MonthlyByokBudgetUsd,
            _settings.DisplayCurrencyCode,
            _settings.CurrencyRatesPerUsd);
        BudgetAlertThresholdPercent = Math.Clamp(_settings.BudgetAlertThresholdPercent, 10, 100);
        SyncChatColorFieldsFromModel();
    }

    [RelayCommand]
    private void TestDesktopNotification()
    {
        DesktopNotificationRequested?.Invoke(
            "KryonDesk — Test Notification",
            "Windows native notification and custom sound are working.",
            DesktopNotificationKind.Test,
            true);
        ShowToast("Sent test Windows notification.", "info");
    }

    [RelayCommand]
    private void RequestExportBackup()
    {
        if (string.IsNullOrEmpty(BackupPassphrase) || BackupPassphrase.Length < KryonDesk.Core.Security.EncryptedBackupService.MinPassphraseLength)
        {
            ShowToast($"Backup passphrase must be at least {KryonDesk.Core.Security.EncryptedBackupService.MinPassphraseLength} characters.", "warn");
            return;
        }
        if (!string.Equals(BackupPassphrase, BackupPassphraseConfirm, StringComparison.Ordinal))
        {
            ShowToast("Backup passphrase confirmation does not match.", "warn");
            return;
        }
        ExportBackupRequested?.Invoke();
    }

    [RelayCommand]
    private void RequestRestoreBackup()
    {
        if (string.IsNullOrEmpty(BackupPassphrase) || BackupPassphrase.Length < KryonDesk.Core.Security.EncryptedBackupService.MinPassphraseLength)
        {
            ShowToast($"Enter the backup passphrase (min {KryonDesk.Core.Security.EncryptedBackupService.MinPassphraseLength} characters) before restoring.", "warn");
            return;
        }
        RestoreBackupRequested?.Invoke();
    }

    public void ExportEncryptedBackupToFile(string outputPath)
    {
        try
        {
            var result = KryonDesk.Core.Security.EncryptedBackupService.CreateBackup(_store.Paths, outputPath, BackupPassphrase);
            BackupPassphrase = string.Empty;
            BackupPassphraseConfirm = string.Empty;
            var sizeKb = Math.Max(1, result.ArchiveBytes / 1024);
            BackupStatusMessage = $"Backup created: {result.FileCount} files ({sizeKb:N0} KB, {result.PortableSecretsCount} encrypted secrets).";
            ShowToast("Encrypted portable backup created.", "success");
        }
        catch (Exception ex)
        {
            _log.Error("Backup", "Failed to create encrypted backup", ex);
            BackupStatusMessage = $"Export failed: {ex.Message}";
            ShowToast($"Backup export failed: {ex.Message}", "error");
        }
    }

    public void RestoreEncryptedBackupFromFile(string backupPath)
    {
        var passphrase = BackupPassphrase;
        AskConfirm(
            "Restore Encrypted Backup",
            "Overwrite portable settings, encrypted keys, automations, and conversations from this backup? A safety copy of current JSON configs will be saved to data/backups/.",
            () =>
            {
                try
                {
                    var result = KryonDesk.Core.Security.EncryptedBackupService.RestoreBackup(_store.Paths, backupPath, passphrase);
                    BackupPassphrase = string.Empty;
                    BackupPassphraseConfirm = string.Empty;
                    ReloadWorkspaceAfterRestore();
                    BackupStatusMessage = $"Restored {result.RestoredFileCount} files ({result.ReEncryptedSecretsCount} secrets re-encrypted with local DPAPI).";
                    ShowToast("Encrypted backup restored successfully.", "success");
                }
                catch (Exception ex)
                {
                    _log.Error("Backup", "Failed to restore encrypted backup", ex);
                    BackupStatusMessage = $"Restore failed: {ex.Message}";
                    ShowToast($"Backup restore failed: {ex.Message}", "error");
                }
            });
    }

    private void ReloadWorkspaceAfterRestore()
    {
        _settings = _store.LoadSettings();
        _providers = _store.LoadProviders();
        _accounts = _store.LoadAccounts(_providers);
        _projects = _store.LoadProjects();
        _sshHosts = _store.LoadSshHosts();
        _conversations = _store.LoadConversations();
        _automations = _store.LoadAutomations();
        _plugins = _store.LoadPlugins();

        ApplySettingsToVm();
        RebuildAccountCollections();
        RebuildProviderCollections();
        _activeConversation = _conversations.OrderByDescending(c => c.UpdatedAt).FirstOrDefault()
                              ?? CreateFreshConversation(project: null);
        RebuildSidebarCollections();
        ReloadAuxCollections();
        InitializeConnectors();
        RefreshUsageSummary();
        LoadConversationIntoView(_activeConversation);

        // Reset dan muat ulang status/kuota CLI agar tidak menampilkan sisa akun sebelum restore
        Interlocked.Increment(ref _agyQuotaVersion);
        Interlocked.Increment(ref _copilotQuotaVersion);
        AgyQuotaGroups.Clear();
        OnPropertyChanged(nameof(HasAgyQuotaGroups));
        AgyQuotaSummary = "Refreshing Antigravity quota...";
        HasCopilotQuota = false;
        CopilotCreditsSummary = "Refreshing Copilot quota...";
        NotifyActiveAccountFooterChanged();

        FireAndForget(RefreshAgyStatusAsync(), nameof(RefreshAgyStatusAsync));
        FireAndForget(RefreshCopilotStatusAsync(), nameof(RefreshCopilotStatusAsync));
        FireAndForget(RefreshAgyQuotaAsync(force: true), nameof(RefreshAgyQuotaAsync));
        FireAndForget(RefreshCopilotQuotaAsync(force: true), nameof(RefreshCopilotQuotaAsync));
    }

    [RelayCommand]
    private void PreviewNotificationSound()
    {
        _settings.NotificationSoundId = NotificationSoundCatalog.NormalizeId(SelectedNotificationSoundOption?.Id);
        _settings.NotificationVolume = Math.Clamp(NotificationVolume, 0, 100);
        PreviewNotificationSoundRequested?.Invoke();
    }

    public void ImportCustomNotificationSound(string sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            ShowToast("Selected WAV file does not exist.", "warn");
            return;
        }

        try
        {
            var info = new FileInfo(sourceFilePath);
            if (info.Length is < 44 or > WavAudioProcessor.MaxCustomWavBytes)
            {
                ShowToast("Custom WAV must be between 44 bytes and 5 MB.", "warn");
                return;
            }

            var bytes = File.ReadAllBytes(sourceFilePath);
            if (!WavAudioProcessor.IsValidWavHeader(bytes))
            {
                ShowToast("Selected file is not a valid RIFF WAV audio file.", "error");
                return;
            }

            Directory.CreateDirectory(_store.Paths.SoundsDirectory);
            const string destFileName = "custom-notification.wav";
            var destPath = Path.Combine(_store.Paths.SoundsDirectory, destFileName);
            File.WriteAllBytes(destPath, bytes);

            CustomNotificationSoundFileName = destFileName;
            _settings.CustomNotificationSoundFileName = destFileName;
            _settings.NotificationSoundId = NotificationSoundCatalog.CustomSoundId;
            _suppressNotificationPersist = true;
            try
            {
                SelectedNotificationSoundOption = AvailableNotificationSounds.FirstOrDefault(s =>
                    s.Id == NotificationSoundCatalog.CustomSoundId);
            }
            finally
            {
                _suppressNotificationPersist = false;
            }

            _store.SaveSettings(_settings);
            ShowToast($"Imported custom sound '{Path.GetFileName(sourceFilePath)}'.", "success");
            PreviewNotificationSoundRequested?.Invoke();
        }
        catch (Exception ex)
        {
            _log.Error("Notifications", "Failed to import custom WAV sound", ex);
            ShowToast($"Failed to import WAV: {ex.Message}", "error");
        }
    }

    private void RefreshUsageSummary()
    {
        var accountBasedProviderIds = new HashSet<string>(
            _providers.Where(p => p.IsAccountBased).Select(p => p.Id),
            StringComparer.OrdinalIgnoreCase);

        bool IsAccountBasedUsageEntry(UsageEntry entry)
        {
            if (accountBasedProviderIds.Contains(entry.ProviderId))
            {
                return true;
            }

            var pid = entry.ProviderId ?? string.Empty;
            var pname = entry.ProviderName ?? string.Empty;
            return pid.Contains("antigravity", StringComparison.OrdinalIgnoreCase)
                || pid.Contains("copilot", StringComparison.OrdinalIgnoreCase)
                || pid.Contains("github-models", StringComparison.OrdinalIgnoreCase)
                || pname.Contains("Antigravity", StringComparison.OrdinalIgnoreCase)
                || pname.Contains("GitHub Copilot", StringComparison.OrdinalIgnoreCase);
        }

        var usage = _store.LoadUsage();
        var byokEntries = usage.Entries
            .Where(e => !IsAccountBasedUsageEntry(e))
            .OrderByDescending(x => x.LastUsedAt)
            .ToList();

        var activeCurrency = CurrencyCatalog.Resolve(_settings.DisplayCurrencyCode);
        var activeRates = _settings.CurrencyRatesPerUsd;
        Services.AppCurrencyManager.Apply(activeCurrency.Code, activeRates);
        UsageCostHeaderText = $"Est. Cost ({activeCurrency.Code})";
        MonthlyBudgetInputLabel = $"Monthly Limit ({activeCurrency.Code}, 0 = off)";
        var currentRate = CurrencyCatalog.GetRatePerUsd(activeCurrency.Code, activeRates);
        var rateSource = activeCurrency.Code.Equals("USD", StringComparison.OrdinalIgnoreCase)
            ? "Base currency"
            : _settings.CurrencyRatesUpdatedAt.HasValue
                ? $"1 USD = {currentRate:N2} {activeCurrency.Code} · updated {_settings.CurrencyRatesUpdatedAt.Value.ToLocalTime():MMM d, HH:mm}"
                : $"1 USD ≈ {currentRate:N2} {activeCurrency.Code} (built-in estimate)";
        CurrencyRateStatusText = rateSource;

        UsageEntries.Clear();
        DisplayUsageEntries.Clear();
        foreach (var e in byokEntries)
        {
            UsageEntries.Add(e);
            DisplayUsageEntries.Add(new UsageEntryDisplayViewModel
            {
                ModelId = e.ModelId,
                ProviderName = e.ProviderName,
                MetaText = $"{e.Requests:N0} req · {e.TotalTokens:N0} tok",
                CostText = CurrencyCatalog.FormatCost(e.EstimatedCostUsd, activeCurrency.Code, activeRates)
            });
        }

        TotalUsageRequests = byokEntries.Sum(e => (long)e.Requests);
        TotalUsageTokens = byokEntries.Sum(e => e.TotalTokens);
        TotalUsageCostText = CurrencyCatalog.FormatCost(byokEntries.Sum(e => e.EstimatedCostUsd), activeCurrency.Code, activeRates);

        var analytics = ByokBudgetAnalyticsHelper.ComputeAnalytics(
            usage,
            _conversations,
            _projects,
            _providers,
            _settings.MonthlyByokBudgetUsd,
            _settings.BudgetAlertThresholdPercent,
            currencyCode: activeCurrency.Code,
            exchangeRates: activeRates);

        ProjectCostBreakdowns.Clear();
        var totalAllProjectsCost = analytics.Projects.Sum(p => p.TotalCostUsd);
        foreach (var proj in analytics.Projects)
        {
            var sharePct = totalAllProjectsCost > 0
                ? (proj.TotalCostUsd / totalAllProjectsCost) * 100.0
                : 0.0;
            ProjectCostBreakdowns.Add(new ProjectCostBreakdownViewModel
            {
                ProjectName = proj.ProjectName,
                RequestsText = $"{proj.Requests:N0} req",
                TokensText = $"{proj.TotalTokens:N0} tok",
                TotalCostText = CurrencyCatalog.FormatCost(proj.TotalCostUsd, activeCurrency.Code, activeRates),
                MonthlyCostText = $"This month: {CurrencyCatalog.FormatCost(proj.CurrentMonthCostUsd, activeCurrency.Code, activeRates)}",
                ShareRatio = proj.ShareRatio * 100.0,
                SharePercentText = totalAllProjectsCost > 0 ? $"{sharePct:0.0}%" : "-"
            });
        }
        OnPropertyChanged(nameof(HasProjectCostBreakdowns));

        var budget = analytics.Budget;
        CurrentMonthByokCostText = CurrencyCatalog.FormatCost(budget.CurrentMonthCostUsd, activeCurrency.Code, activeRates);
        HasMonthlyBudgetConfigured = budget.Status != ByokBudgetStatus.Disabled;
        BudgetStatusText = budget.HeadlineText;
        BudgetDetailText = budget.DetailText;
        BudgetProgressValue = budget.ProgressRatio * 100.0;

        (BudgetBarBrush, BudgetBadgeForeground, BudgetBadgeBackground) = budget.Status switch
        {
            ByokBudgetStatus.Exceeded => ("#f87171", "#f87171", "#3b171b"),
            ByokBudgetStatus.Warning => ("#fbbf24", "#fbbf24", "#352912"),
            ByokBudgetStatus.Normal => ("#34d399", "#34d399", "#132c22"),
            _ => ("#3b82f6", "#9a9aa6", "#1f1f28")
        };

        IsBudgetAlertActive = budget.Status is ByokBudgetStatus.Warning or ByokBudgetStatus.Exceeded;
        BudgetAlertBannerText = budget.DetailText;

        if (IsBudgetAlertActive)
        {
            var alertKey = $"{budget.CurrentMonthKey}:{budget.Status}:{budget.MonthlyBudgetUsd:0.##}:{budget.AlertThresholdPercent}";
            if (!string.Equals(_lastNotifiedBudgetAlertKey, alertKey, StringComparison.Ordinal))
            {
                _lastNotifiedBudgetAlertKey = alertKey;
                var toastKind = budget.Status == ByokBudgetStatus.Exceeded ? "error" : "warn";
                ShowToast(budget.DetailText, toastKind);
                DesktopNotificationRequested?.Invoke(
                    budget.Status == ByokBudgetStatus.Exceeded ? "KryonDesk — Monthly Budget Exceeded" : "KryonDesk — Budget Alert",
                    budget.DetailText,
                    DesktopNotificationKind.ApprovalRequired,
                    false);
            }
        }

        HoverUsageItems.Clear();
        var maxTokens = Math.Max(1L, byokEntries.GroupBy(e => e.ProviderId).Select(g => g.Sum(x => x.TotalTokens)).DefaultIfEmpty(0).Max());
        foreach (var provider in _providers.Where(p => p.Enabled && !p.IsAccountBased))
        {
            var providerEntries = byokEntries.Where(e => e.ProviderId.Equals(provider.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            var reqs = providerEntries.Sum(e => (long)e.Requests);
            var toks = providerEntries.Sum(e => e.TotalTokens);
            var cost = providerEntries.Sum(e => e.EstimatedCostUsd);
            HoverUsageItems.Add(new ProviderUsageHoverItem
            {
                ProviderName = provider.Name,
                RequestsText = $"{reqs:N0} req",
                TokensText = $"{toks:N0} tok",
                CostText = CurrencyCatalog.FormatCost(cost, activeCurrency.Code, activeRates),
                UsageRatio = toks <= 0 ? 0 : Math.Clamp((double)toks / maxTokens, 0.04, 1.0)
            });
        }

        OnPropertyChanged(nameof(HasByokUsageProviders));
        OnPropertyChanged(nameof(HasByokUsageSummary));
    }

    [RelayCommand]
    private async Task RefreshCurrencyRatesAsync()
    {
        if (IsRefreshingCurrencyRates) return;
        IsRefreshingCurrencyRates = true;
        try
        {
            var rates = await CurrencyCatalog.FetchLiveRatesAsync(SharedHttpClientFactory.Shared);
            _settings.CurrencyRatesPerUsd = rates;
            _settings.CurrencyRatesUpdatedAt = DateTimeOffset.UtcNow;
            Services.AppCurrencyManager.Apply(_settings.DisplayCurrencyCode, _settings.CurrencyRatesPerUsd);
            MonthlyByokBudgetText = CurrencyCatalog.FormatEditableBudgetInput(
                _settings.MonthlyByokBudgetUsd,
                _settings.DisplayCurrencyCode,
                _settings.CurrencyRatesPerUsd);
            _store.SaveSettings(_settings);
            foreach (var msg in Messages)
            {
                if (msg.Model.Usage is { TotalTokens: > 0 } u)
                {
                    msg.UsageText = $"{u.TotalTokens:N0} tok" +
                                    (u.EstimatedCostUsd > 0 ? $" · {Services.AppCurrencyManager.Format(u.EstimatedCostUsd)}" : string.Empty);
                }
            }
            RefreshUsageSummary();
            ShowToast("Updated live exchange rates (USD reference).", "success");
        }
        catch (Exception ex)
        {
            _log.Warn("Currency", $"Failed to fetch live currency rates: {ex.Message}");
            ShowToast($"Could not refresh exchange rates: {ex.Message}", "warn");
        }
        finally
        {
            IsRefreshingCurrencyRates = false;
        }
    }

    [RelayCommand]
    private void SaveByokBudget()
    {
        var activeCode = CurrencyCatalog.NormalizeCode(_settings.DisplayCurrencyCode);
        var activeRates = _settings.CurrencyRatesPerUsd;
        var def = CurrencyCatalog.Resolve(activeCode);
        var raw = (MonthlyByokBudgetText ?? string.Empty).Trim()
            .Replace(def.Symbol.Trim(), string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("$", string.Empty, StringComparison.Ordinal)
            .Replace(",", string.Empty, StringComparison.Ordinal)
            .Trim();

        double parsedLocalBudget = 0;
        if (!string.IsNullOrWhiteSpace(raw) &&
            (!double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out parsedLocalBudget) ||
             parsedLocalBudget < 0 ||
             double.IsNaN(parsedLocalBudget) ||
             double.IsInfinity(parsedLocalBudget)))
        {
            ShowToast($"Enter a valid non-negative {activeCode} budget (or 0 to disable).", "warn");
            return;
        }

        var usdBudget = parsedLocalBudget > 0
            ? CurrencyCatalog.ConvertToUsd(parsedLocalBudget, activeCode, activeRates)
            : 0.0;

        var clampedThreshold = Math.Clamp(BudgetAlertThresholdPercent, 10, 100);
        BudgetAlertThresholdPercent = clampedThreshold;
        _settings.MonthlyByokBudgetUsd = usdBudget;
        _settings.BudgetAlertThresholdPercent = clampedThreshold;
        MonthlyByokBudgetText = CurrencyCatalog.FormatEditableBudgetInput(usdBudget, activeCode, activeRates);
        _lastNotifiedBudgetAlertKey = string.Empty;
        _store.SaveSettings(_settings);
        RefreshUsageSummary();
        ShowToast(usdBudget > 0
            ? $"Monthly BYOK budget set to {CurrencyCatalog.FormatCost(usdBudget, activeCode, activeRates, compactBudget: true)} (alert at {clampedThreshold}%)."
            : "Monthly BYOK budget alert disabled.", "success");
    }

    [RelayCommand]
    private void ResetUsageStats()
    {
        AskConfirm("Reset Usage Stats", "Clear local token & cost usage history?", () =>
        {
            _store.SaveUsage(new UsageSummary());
            RefreshUsageSummary();
            ShowToast("Usage stats reset.", "info");
        });
    }

    // ==================== SSH Hosts Commands ====================

    [RelayCommand]
    private void AddSshHost()
    {
        if (string.IsNullOrWhiteSpace(NewSshName) || string.IsNullOrWhiteSpace(NewSshHost))
        {
            ShowToast("SSH name and host are required.", "warn");
            return;
        }
        var cfg = new SshHostConfig
        {
            Name = NewSshName.Trim(),
            Host = NewSshHost.Trim(),
            Port = NewSshPort <= 0 ? 22 : NewSshPort,
            Username = NewSshUser.Trim(),
            IdentityFile = NewSshKeyFile.Trim(),
            DefaultRemotePath = string.IsNullOrWhiteSpace(NewSshRemotePath) ? "~" : NewSshRemotePath.Trim()
        };
        _sshHosts.Add(cfg);
        _store.SaveSshHosts(_sshHosts);
        if (!_projects.Any(p => p.HostMode == HostMode.Ssh && p.SshHostId == cfg.Id))
        {
            _projects.Add(new ProjectItem
            {
                Name = cfg.Name,
                LocalPath = cfg.DefaultRemotePath,
                HostMode = HostMode.Ssh,
                SshHostId = cfg.Id,
                LastOpenedAt = DateTimeOffset.UtcNow
            });
            _store.SaveProjects(_projects);
        }
        NewSshName = NewSshHost = NewSshUser = NewSshKeyFile = string.Empty;
        NewSshPort = 22;
        NewSshRemotePath = "~";
        ReloadAuxCollections();
        RebuildSidebarCollections();
        ShowToast($"Added SSH host '{cfg.Name}'.", "success");
    }

    [RelayCommand]
    private void DeleteSshHost(SshHostConfig host)
    {
        _sshHosts.Remove(host);
        _store.SaveSshHosts(_sshHosts);
        var removedProjects = _projects.RemoveAll(p => p.HostMode == HostMode.Ssh && p.SshHostId == host.Id);
        if (removedProjects > 0)
        {
            _store.SaveProjects(_projects);
            if (SelectedProject is not null && SelectedProject.SshHostId == host.Id)
            {
                SelectedProject = null;
            }
        }
        if (SelectedSshHost?.Id == host.Id) SelectLocalHost();
        ReloadAuxCollections();
        RebuildSidebarCollections();
        ShowToast($"Removed SSH host '{host.Name}'.", "info");
    }

}
