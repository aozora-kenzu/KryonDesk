using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KryonDesk.Core.Agy;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;

namespace KryonDesk.App.ViewModels;

// Partial class khusus manajemen tab Settings -> Accounts (Antigravity CLI & GitHub Copilot multi-akun manual tanpa auto-rotasi)
public sealed partial class MainWindowViewModel
{
    private readonly AgyCliBinaryService? _agyBinary;
    private readonly AgyUsageService? _agyUsage;
    private CliAccountsStoreData _accounts = new();
    private DateTimeOffset _lastAgyQuotaRefresh = DateTimeOffset.MinValue;
    private int _agyQuotaVersion;
    private bool _suppressProviderEnableCallbacks;

    // Antigravity CLI runtime & binary status
    [ObservableProperty] private bool _isAgyProviderEnabled = true;
    [ObservableProperty] private bool _isCopilotProviderEnabled = true;
    [ObservableProperty] private string _agyCliStatusText = "Checking Antigravity CLI...";
    [ObservableProperty] private bool _isAgyCliInstalled;
    [ObservableProperty] private bool _isAgyPortableInstalled;
    [ObservableProperty] private bool _isAgyUpdateAvailable;
    [ObservableProperty] private string _agyLatestVersionText = string.Empty;
    [ObservableProperty] private bool _isAgyInPath;
    [ObservableProperty] private bool _isAddingAgyToPath;
    [ObservableProperty] private bool _isInstallingAgyCli;
    [ObservableProperty] private string _agyExecutablePath = string.Empty;
    [ObservableProperty] private bool _agyUseSandbox;
    [ObservableProperty] private bool _agyDisableTelemetry;
    [ObservableProperty] private bool _isRefreshingAgyQuota;
    [ObservableProperty] private string _agyQuotaSummary = "Sign in to an Antigravity CLI account to view live quota";
    [ObservableProperty] private string _agyQuotaSource = string.Empty;

    // Form tambah akun baru
    [ObservableProperty] private string _newAgyAccountLabel = string.Empty;
    [ObservableProperty] private string _newCopilotAccountLabel = string.Empty;
    [ObservableProperty] private string _newCopilotAccountPat = string.Empty;

    // Hover Orchestrator submenu di Model Picker
    [ObservableProperty] private ModelListItemViewModel? _hoveredOrchestratorItem;
    public ObservableCollection<ModelListItemViewModel> HoveredOrchestratorModels { get; } = [];

    // Koleksi multi-akun & kuota Agy
    public ObservableCollection<AgyAccountItemViewModel> AgyAccounts { get; } = [];
    public ObservableCollection<CopilotAccountItemViewModel> CopilotAccounts { get; } = [];
    public ObservableCollection<AgyQuotaGroupViewModel> AgyQuotaGroups { get; } = [];

    public bool HasAgyAccounts => AgyAccounts.Count > 0;
    public bool HasCopilotAccounts => CopilotAccounts.Count > 0;
    public bool HasAgyQuotaGroups => AgyQuotaGroups.Count > 0;
    public bool CanInstallAgyCli => !IsInstallingAgyCli && !IsAgyPortableInstalled;
    public bool CanUpdateAgyCli => !IsInstallingAgyCli && IsAgyPortableInstalled && IsAgyUpdateAvailable;
    public bool CanAddAgyToPath => !IsInstallingAgyCli && !IsAddingAgyToPath && IsAgyCliInstalled && !IsAgyInPath;
    public bool CanInstallCopilotCli => !IsInstallingCopilotCli && !IsCopilotPortableInstalled;
    public bool CanUpdateCopilotCli => !IsInstallingCopilotCli && IsCopilotPortableInstalled && IsCopilotUpdateAvailable;
    public bool CanAddCopilotToPath => !IsInstallingCopilotCli && !IsAddingCopilotToPath && IsCopilotCliInstalled && !IsCopilotInPath;
    public IBrush AgyCliStatusBrush => SolidColorBrush.Parse(IsAgyCliInstalled ? "#34d399" : "#fbbf24");
    public IBrush CopilotCliStatusBrush => SolidColorBrush.Parse(IsCopilotCliInstalled ? "#34d399" : "#fbbf24");

    public bool IsSettingsAccounts => SettingsTab == "Accounts";
    public bool IsSelectedProviderAntigravity => SelectedProvider?.Kind == ProviderKind.AntigravityCli;
    public bool IsSelectedProviderCopilot => SelectedProvider?.Kind == ProviderKind.GitHubModels;
    public bool ShowAgyQuotaInUsageCard => HasAgyQuotaGroups && (IsSelectedProviderAntigravity || !HasCopilotQuota);
    public bool ShowCopilotQuotaInUsageCard => HasCopilotQuota && (IsSelectedProviderCopilot || !HasAgyQuotaGroups);

    public string ActiveAccountFooterTitle
    {
        get
        {
            if (SelectedProvider?.Kind == ProviderKind.AntigravityCli)
            {
                var acc = _accounts.GetActiveAgyAccount();
                return acc is not null && !string.IsNullOrWhiteSpace(acc.PlanLabel)
                    ? acc.PlanLabel
                    : "Antigravity CLI";
            }

            if (SelectedProvider?.Kind == ProviderKind.GitHubModels)
            {
                var acc = _accounts.GetActiveCopilotAccount();
                if (!string.IsNullOrWhiteSpace(CopilotPlanLabel)) return CopilotPlanLabel;
                return acc is not null && !string.IsNullOrWhiteSpace(acc.PlanLabel)
                    ? acc.PlanLabel
                    : "GitHub Copilot";
            }

            return SelectedProvider?.Name ?? "Providers";
        }
    }

    public string ActiveAccountFooterSubtitle
    {
        get
        {
            if (SelectedProvider?.Kind == ProviderKind.AntigravityCli)
            {
                var acc = _accounts.GetActiveAgyAccount();
                if (acc is null) return "No account added · Open Accounts";
                return acc.IsAuthenticated
                    ? $"Signed in · {acc.DisplayTitle}"
                    : $"Not signed in · {acc.DisplayTitle}";
            }

            if (SelectedProvider?.Kind == ProviderKind.GitHubModels)
            {
                var acc = _accounts.GetActiveCopilotAccount();
                if (acc is null) return "No PAT account · Open Accounts";
                return acc.HasPat
                    ? $"Active · {acc.DisplayTitle}"
                    : $"Awaiting PAT · {acc.DisplayTitle}";
            }

            if (SelectedProvider is null) return "Configure an account or API key";
            if (SelectedProvider.Kind == ProviderKind.CustomOpenAi) return SelectedProvider.BaseUrl;
            return SelectedProvider.HasApiKey ? "API key configured (DPAPI)" : "Awaiting API key";
        }
    }

    public string ActiveAccountFooterButtonText
        => SelectedProvider?.IsAccountBased == true ? "Accounts" : "API Settings";

    public string ActiveAccountSettingsTab
        => SelectedProvider?.IsAccountBased == true ? "Accounts" : "Providers";

    public string ActiveModelIconName
    {
        get
        {
            if (SelectedModel is null) return "sparkles";
            var probe = $"{SelectedModel.Id} {SelectedModel.DisplayName}".ToLowerInvariant();
            if (probe.Contains("claude")) return "claude";
            if (SelectedModel.ProviderKind == ProviderKind.AntigravityCli && AgyAcpClient.IsAutoModel(SelectedModel.Id))
            {
                return "gemini";
            }
            if (probe.Contains("gemini") || probe.Contains("neon") || probe.Contains("carbon") || probe.Contains("helium") || probe.Contains("hydrogen"))
            {
                return "gemini";
            }
            if (SelectedModel.Id.Equals("auto", StringComparison.OrdinalIgnoreCase)) return "bot";
            return "sparkles";
        }
    }

    public IBrush ActiveModelIconBrush => ActiveModelIconName switch
    {
        "claude" => SolidColorBrush.Parse("#D97757"),
        "gemini" => SolidColorBrush.Parse("#3689FF"),
        _ => SolidColorBrush.Parse("#a78bfa")
    };

    partial void OnIsAgyCliInstalledChanged(bool value)
    {
        OnPropertyChanged(nameof(AgyCliStatusBrush));
        NotifyAgyActionStatesChanged();
        OnPropertyChanged(nameof(HasAnyConfiguredProvider));
        OnPropertyChanged(nameof(NeedsProviderSetup));
    }
    partial void OnIsCopilotCliInstalledChanged(bool value)
    {
        OnPropertyChanged(nameof(CopilotCliStatusBrush));
        NotifyCopilotActionStatesChanged();
        OnPropertyChanged(nameof(HasAnyConfiguredProvider));
        OnPropertyChanged(nameof(NeedsProviderSetup));
    }
    partial void OnIsCopilotPortableInstalledChanged(bool value) => NotifyCopilotActionStatesChanged();
    partial void OnIsCopilotUpdateAvailableChanged(bool value) => NotifyCopilotActionStatesChanged();
    partial void OnIsCopilotInPathChanged(bool value) => NotifyCopilotActionStatesChanged();
    partial void OnIsAddingCopilotToPathChanged(bool value) => NotifyCopilotActionStatesChanged();
    partial void OnIsInstallingCopilotCliChanged(bool value) => NotifyCopilotActionStatesChanged();
    partial void OnIsAgyPortableInstalledChanged(bool value) => NotifyAgyActionStatesChanged();
    partial void OnIsAgyUpdateAvailableChanged(bool value) => NotifyAgyActionStatesChanged();
    partial void OnIsAgyInPathChanged(bool value) => NotifyAgyActionStatesChanged();
    partial void OnIsAddingAgyToPathChanged(bool value) => NotifyAgyActionStatesChanged();
    partial void OnIsInstallingAgyCliChanged(bool value) => NotifyAgyActionStatesChanged();
    partial void OnHasCopilotQuotaChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowAgyQuotaInUsageCard));
        OnPropertyChanged(nameof(ShowCopilotQuotaInUsageCard));
    }
    partial void OnCopilotPlanLabelChanged(string value) => NotifyActiveAccountFooterChanged();

    partial void OnIsAgyProviderEnabledChanged(bool value)
    {
        if (_suppressProviderEnableCallbacks) return;
        SetAccountProviderEnabled(ProviderKind.AntigravityCli, value);
    }

    partial void OnIsCopilotProviderEnabledChanged(bool value)
    {
        if (_suppressProviderEnableCallbacks) return;
        SetAccountProviderEnabled(ProviderKind.GitHubModels, value);
    }

    private void SetAccountProviderEnabled(ProviderKind kind, bool enabled)
    {
        var provider = _providers.FirstOrDefault(p => p.Kind == kind);
        if (provider is null || provider.Enabled == enabled) return;
        provider.Enabled = enabled;
        _store.SaveProviders(_providers);
        RefreshAvailableModels();
        RefreshUsageSummary();
        ShowToast($"{provider.Name} {(enabled ? "enabled" : "disabled")}.", "info");
    }

    private void NotifyAgyActionStatesChanged()
    {
        OnPropertyChanged(nameof(CanInstallAgyCli));
        OnPropertyChanged(nameof(CanUpdateAgyCli));
        OnPropertyChanged(nameof(CanAddAgyToPath));
    }

    private void NotifyCopilotActionStatesChanged()
    {
        OnPropertyChanged(nameof(CanInstallCopilotCli));
        OnPropertyChanged(nameof(CanUpdateCopilotCli));
        OnPropertyChanged(nameof(CanAddCopilotToPath));
    }

    private void NotifyActiveAccountFooterChanged()
    {
        OnPropertyChanged(nameof(IsSelectedProviderAntigravity));
        OnPropertyChanged(nameof(IsSelectedProviderCopilot));
        OnPropertyChanged(nameof(ActiveAccountFooterTitle));
        OnPropertyChanged(nameof(ActiveAccountFooterSubtitle));
        OnPropertyChanged(nameof(ActiveAccountFooterButtonText));
        OnPropertyChanged(nameof(ActiveAccountSettingsTab));
        OnPropertyChanged(nameof(ShowAgyQuotaInUsageCard));
        OnPropertyChanged(nameof(ShowCopilotQuotaInUsageCard));
        OnPropertyChanged(nameof(ActiveModelIconName));
        OnPropertyChanged(nameof(ActiveModelIconBrush));
        OnPropertyChanged(nameof(HasAnyConfiguredProvider));
        OnPropertyChanged(nameof(NeedsProviderSetup));
    }

    private void SyncAccountProviderToggleStates()
    {
        _suppressProviderEnableCallbacks = true;
        try
        {
            IsAgyProviderEnabled = _providers.FirstOrDefault(p => p.Kind == ProviderKind.AntigravityCli)?.Enabled ?? true;
            IsCopilotProviderEnabled = _providers.FirstOrDefault(p => p.Kind == ProviderKind.GitHubModels)?.Enabled ?? true;
        }
        finally
        {
            _suppressProviderEnableCallbacks = false;
        }
    }

    private void RebuildAccountCollections()
    {
        var activeAgyId = _accounts.GetActiveAgyAccount()?.Id;
        AgyAccounts.Clear();
        foreach (var acc in _accounts.AgyAccounts)
        {
            var isActive = activeAgyId is not null && acc.Id.Equals(activeAgyId, StringComparison.OrdinalIgnoreCase);
            AgyAccounts.Add(new AgyAccountItemViewModel(acc, isActive));
        }

        var activeCopilotId = _accounts.GetActiveCopilotAccount()?.Id;
        CopilotAccounts.Clear();
        foreach (var acc in _accounts.CopilotAccounts)
        {
            var isActive = activeCopilotId is not null && acc.Id.Equals(activeCopilotId, StringComparison.OrdinalIgnoreCase);
            CopilotAccounts.Add(new CopilotAccountItemViewModel(acc, isActive));
        }

        OnPropertyChanged(nameof(HasAgyAccounts));
        OnPropertyChanged(nameof(HasCopilotAccounts));
        NotifyActiveAccountFooterChanged();
    }

    public void PrepareOrchestratorHover(ModelListItemViewModel orchItem)
    {
        HoveredOrchestratorItem = orchItem;
        HoveredOrchestratorModels.Clear();
        foreach (var sub in orchItem.SubModels)
        {
            HoveredOrchestratorModels.Add(sub);
        }
    }

    // ==================== Antigravity CLI Binary & Runtime Commands ====================

    [RelayCommand]
    private async Task RefreshAgyStatusAsync()
    {
        if (_agyBinary is null) return;
        try
        {
            var status = await _agyBinary.DetectAsync(_settings.AgyExecutablePath);
            var inPath = status.IsInstalled && _agyBinary.IsDirectoryInWindowsPath(status.ExecutablePath);
            var latestVersion = string.Empty;
            var updateAvailable = false;

            if (status.IsInstalled && status.IsPortable)
            {
                var (okManifest, manifestVer, _) = await _agyBinary.CheckLatestManifestVersionAsync();
                if (okManifest && !string.IsNullOrWhiteSpace(manifestVer))
                {
                    latestVersion = manifestVer;
                    updateAvailable = AgyCliBinaryService.IsNewerVersion(manifestVer, status.Version);
                }
            }

            // Cek status autentikasi setiap profil akun yang tersimpan secara terisolasi
            var authResults = new List<(AgyAccountProfile Profile, AgyAuthStatus Auth)>();
            if (status.IsInstalled)
            {
                foreach (var acc in _accounts.AgyAccounts.ToList())
                {
                    var auth = await _agyBinary.CheckAuthStatusAsync(acc.Id, _settings.AgyExecutablePath);
                    authResults.Add((acc, auth));
                }
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsAgyCliInstalled = status.IsInstalled;
                IsAgyPortableInstalled = status.IsInstalled && status.IsPortable;
                IsAgyInPath = inPath;
                AgyLatestVersionText = latestVersion;
                IsAgyUpdateAvailable = updateAvailable;
                AgyCliStatusText = status.IsInstalled
                    ? (updateAvailable
                        ? $"agy {status.Version} ({status.SourceLabel}) · v{latestVersion} available"
                        : $"agy {status.Version} ({status.SourceLabel})")
                    : "Antigravity CLI (agy) not installed";

                var changed = false;
                foreach (var (profile, auth) in authResults)
                {
                    if (auth.CheckFailed) continue;
                    // Pastikan profil belum dihapus saat pengecekan auth berlangsung
                    if (!_accounts.AgyAccounts.Contains(profile)) continue;

                    var newEmail = auth.IsAuthenticated && auth.AccountLabel.Contains('@')
                        ? auth.AccountLabel
                        : (auth.IsAuthenticated ? profile.Email : string.Empty);

                    if (profile.IsAuthenticated != auth.IsAuthenticated ||
                        !string.Equals(profile.Email, newEmail, StringComparison.Ordinal))
                    {
                        profile.IsAuthenticated = auth.IsAuthenticated;
                        profile.Email = newEmail;
                        changed = true;
                    }
                }

                if (changed)
                {
                    _store.SaveAccounts(_accounts);
                }
                RebuildAccountCollections();
            });
        }
        catch (OperationCanceledException)
        {
            // Abaikan pembatalan normal
        }
        catch (Exception ex)
        {
            _log.Error("Agy", "Failed to refresh Antigravity CLI status", ex);
        }
    }

    [RelayCommand]
    private Task InstallAgyCliAsync() => InstallOrUpdateAgyCliCoreAsync(isUpdate: false);

    [RelayCommand]
    private Task UpdateAgyCliAsync() => InstallOrUpdateAgyCliCoreAsync(isUpdate: true);

    private async Task InstallOrUpdateAgyCliCoreAsync(bool isUpdate)
    {
        if (_agyBinary is null || IsInstallingAgyCli) return;
        IsInstallingAgyCli = true;
        AgyCliStatusText = isUpdate ? "Updating portable Antigravity CLI..." : "Installing portable Antigravity CLI...";
        try
        {
            var progress = new Progress<string>(msg => Dispatcher.UIThread.Post(() => AgyCliStatusText = msg));
            var (ok, message, status) = await _agyBinary.InstallOrUpdateAsync(installPortable: true, progress);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsAgyCliInstalled = status.IsInstalled;
                IsAgyPortableInstalled = status.IsInstalled && status.IsPortable;
                IsAgyUpdateAvailable = false;
                AgyCliStatusText = status.IsInstalled
                    ? $"agy {status.Version} ({status.SourceLabel})"
                    : message;
                ShowToast(message, ok ? "success" : "error");
            });
            if (ok)
            {
                await RefreshAgyStatusAsync();
            }
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                AgyCliStatusText = $"Install failed: {ex.Message}";
                ShowToast(AgyCliStatusText, "error");
            });
        }
        finally
        {
            IsInstallingAgyCli = false;
        }
    }

    [RelayCommand]
    private async Task AddAgyToPathAsync()
    {
        if (_agyBinary is null || IsAddingAgyToPath) return;
        IsAddingAgyToPath = true;
        try
        {
            var bin = await _agyBinary.DetectAsync(_settings.AgyExecutablePath);
            if (!bin.IsInstalled)
            {
                ShowToast("Install Antigravity CLI first before adding it to PATH.", "warn");
                return;
            }

            var (ok, msg) = _agyBinary.AddToUserPath(bin.ExecutablePath);
            IsAgyInPath = _agyBinary.IsDirectoryInWindowsPath(bin.ExecutablePath);
            if (_copilotBinary is not null && IsCopilotCliInstalled)
            {
                // Jangan turunkan status true jika Copilot terpasang di system PATH di luar data/bin
                IsCopilotInPath = IsCopilotInPath || _copilotBinary.IsDirectoryInWindowsPath();
            }
            ShowToast(msg, ok ? "success" : "error");
        }
        catch (Exception ex)
        {
            _log.Error("Agy", "Failed to add Antigravity CLI to PATH", ex);
            ShowToast($"Failed to add Antigravity CLI to PATH: {ex.Message}", "error");
        }
        finally
        {
            IsAddingAgyToPath = false;
        }
    }

    [RelayCommand]
    private void SaveAgyRuntimeOptions()
    {
        _settings.AgyExecutablePath = AgyExecutablePath.Trim();
        _settings.AgyUseSandbox = AgyUseSandbox;
        _settings.AgyDisableTelemetry = AgyDisableTelemetry;
        _store.SaveSettings(_settings);
        ShowToast("Saved Antigravity CLI runtime options.", "success");
        FireAndForget(RefreshAgyStatusAsync(), nameof(RefreshAgyStatusAsync));
    }

    // ==================== Antigravity CLI Multi-Account Commands ====================

    [RelayCommand]
    private void AddAgyAccount()
    {
        var label = string.IsNullOrWhiteSpace(NewAgyAccountLabel)
            ? $"Account {_accounts.AgyAccounts.Count + 1}"
            : NewAgyAccountLabel.Trim();

        var profile = new AgyAccountProfile
        {
            Id = $"agy-{Guid.NewGuid().ToString("N")[..8]}",
            Label = label,
            PlanLabel = "Antigravity CLI",
            IsAuthenticated = false,
            CreatedAt = DateTimeOffset.UtcNow
        };

        _accounts.AgyAccounts.Add(profile);
        if (string.IsNullOrWhiteSpace(_accounts.ActiveAgyAccountId))
        {
            _accounts.ActiveAgyAccountId = profile.Id;
        }
        _store.SaveAccounts(_accounts);
        AgyCliBinaryService.EnsureAccountHomePrepared(_store.Paths, profile.Id);

        NewAgyAccountLabel = string.Empty;
        RebuildAccountCollections();
        ShowToast($"Added isolated Antigravity profile '{label}'. Click Sign In to authenticate.", "success");
    }

    [RelayCommand]
    private async Task SignInAgyAccountAsync(AgyAccountItemViewModel item)
    {
        if (_agyBinary is null || item.IsBusy) return;
        item.IsBusy = true;
        item.StatusText = "Opening browser sign-in...";
        item.StatusColorHex = "#60a5fa";
        try
        {
            var (ok, message, auth) = await _agyBinary.StartBrowserLoginAsync(item.Id, _settings.AgyExecutablePath);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.Profile.IsAuthenticated = auth.IsAuthenticated;
                if (auth.IsAuthenticated && !string.IsNullOrWhiteSpace(auth.AccountLabel))
                {
                    item.Profile.Email = auth.AccountLabel;
                }
                item.IsAuthenticated = item.Profile.IsAuthenticated;
                item.Email = item.Profile.Email;
                item.StatusText = ok ? "Signed in" : message;
                item.StatusColorHex = ok ? "#34d399" : "#f87171";

                if (string.IsNullOrWhiteSpace(_accounts.ActiveAgyAccountId))
                {
                    _accounts.ActiveAgyAccountId = item.Id;
                }
                _store.SaveAccounts(_accounts);
                RebuildAccountCollections();
                ShowToast(message, ok ? "success" : "error");
            });

            if (ok && string.Equals(_accounts.ActiveAgyAccountId, item.Id, StringComparison.OrdinalIgnoreCase))
            {
                await SyncAgyModelsAsync();
                await RefreshAgyQuotaAsync(force: true);
            }
        }
        catch (Exception ex)
        {
            _log.Error("Agy", $"Sign-in failed for account '{item.DisplayTitle}'", ex);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.StatusText = $"Sign-in failed: {ex.Message}";
                item.StatusColorHex = "#f87171";
                ShowToast($"Antigravity sign-in failed: {ex.Message}", "error");
            });
        }
        finally
        {
            item.IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SignOutAgyAccountAsync(AgyAccountItemViewModel item)
    {
        if (_agyBinary is null || item.IsBusy) return;
        item.IsBusy = true;
        item.StatusText = "Signing out...";
        item.StatusColorHex = "#fbbf24";
        try
        {
            var (ok, message, auth) = await _agyBinary.LogoutAsync(item.Id, _settings.AgyExecutablePath);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.Profile.IsAuthenticated = auth.IsAuthenticated;
                if (!auth.IsAuthenticated)
                {
                    item.Profile.Email = string.Empty;
                }
                _store.SaveAccounts(_accounts);
                RebuildAccountCollections();
                if (string.Equals(_accounts.ActiveAgyAccountId, item.Id, StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref _agyQuotaVersion);
                    AgyQuotaGroups.Clear();
                    OnPropertyChanged(nameof(HasAgyQuotaGroups));
                    AgyQuotaSummary = "Sign in to an Antigravity CLI account to view live quota";
                    NotifyActiveAccountFooterChanged();
                }
                ShowToast(message, ok ? "info" : "warn");
            });
        }
        catch (Exception ex)
        {
            _log.Error("Agy", $"Sign-out failed for account '{item.DisplayTitle}'", ex);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.StatusText = $"Sign-out failed: {ex.Message}";
                item.StatusColorHex = "#f87171";
                ShowToast($"Antigravity sign-out failed: {ex.Message}", "error");
            });
        }
        finally
        {
            item.IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SetActiveAgyAccountAsync(AgyAccountItemViewModel item)
    {
        if (string.Equals(_accounts.ActiveAgyAccountId, item.Id, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _accounts.ActiveAgyAccountId = item.Id;
        item.Profile.LastUsedAt = DateTimeOffset.UtcNow;
        _store.SaveAccounts(_accounts);
        RebuildAccountCollections();
        ShowToast($"Active Antigravity account switched to '{item.DisplayTitle}'.", "success");

        try
        {
            if (item.Profile.IsAuthenticated)
            {
                await RefreshAgyQuotaAsync(force: true);
                await SyncAgyModelsAsync();
            }
            else
            {
                Interlocked.Increment(ref _agyQuotaVersion);
                AgyQuotaGroups.Clear();
                OnPropertyChanged(nameof(HasAgyQuotaGroups));
                AgyQuotaSummary = $"Account '{item.DisplayTitle}' is not signed in yet.";
                NotifyActiveAccountFooterChanged();
            }
        }
        catch (Exception ex)
        {
            _log.Error("Agy", $"Failed to refresh state after switching Antigravity account to '{item.DisplayTitle}'", ex);
        }
    }

    [RelayCommand]
    private void RemoveAgyAccount(AgyAccountItemViewModel item)
    {
        AskConfirm(
            "Remove Antigravity Account",
            $"Remove profile '{item.DisplayTitle}' and delete its isolated portable session folder?",
            () =>
            {
                _accounts.AgyAccounts.Remove(item.Profile);
                if (string.Equals(_accounts.ActiveAgyAccountId, item.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _accounts.ActiveAgyAccountId = _accounts.AgyAccounts.FirstOrDefault()?.Id;
                }
                _store.SaveAccounts(_accounts);
                _agyBinary?.DeleteAccountSessionDirectory(item.Id);
                Interlocked.Increment(ref _agyQuotaVersion);
                RebuildAccountCollections();
                AgyQuotaGroups.Clear();
                OnPropertyChanged(nameof(HasAgyQuotaGroups));
                NotifyActiveAccountFooterChanged();
                ShowToast($"Removed Antigravity account '{item.DisplayTitle}'.", "info");
                var nextActiveAgy = _accounts.GetActiveAgyAccount();
                if (nextActiveAgy?.IsAuthenticated == true)
                {
                    FireAndForget(RefreshAgyQuotaAsync(force: true), nameof(RefreshAgyQuotaAsync));
                }
                else
                {
                    AgyQuotaSummary = nextActiveAgy is null
                        ? "Add an Antigravity account in Settings -> Accounts"
                        : $"Sign in to '{nextActiveAgy.DisplayTitle}' to view live quota";
                }
            });
    }

    // Gabungkan hasil muat ulang akun secara in-place agar referensi profil akun aktif tidak terputus
    private void MergeAccountsFromStoreInPlace(CliAccountsStoreData loaded)
    {
        var loadedAgyById = loaded.AgyAccounts.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        _accounts.AgyAccounts.RemoveAll(a => !loadedAgyById.ContainsKey(a.Id));
        foreach (var src in loaded.AgyAccounts)
        {
            var existing = _accounts.AgyAccounts.FirstOrDefault(a => a.Id.Equals(src.Id, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (!string.IsNullOrWhiteSpace(src.PlanLabel))
                {
                    existing.PlanLabel = src.PlanLabel;
                }
                if (!string.IsNullOrWhiteSpace(src.Email))
                {
                    existing.Email = src.Email;
                }
                if (!string.IsNullOrWhiteSpace(src.Label))
                {
                    existing.Label = src.Label;
                }
                existing.IsAuthenticated = src.IsAuthenticated;
                if (src.LastUsedAt.HasValue && (!existing.LastUsedAt.HasValue || src.LastUsedAt > existing.LastUsedAt))
                {
                    existing.LastUsedAt = src.LastUsedAt;
                }
            }
            else
            {
                _accounts.AgyAccounts.Add(src);
            }
        }

        if (string.IsNullOrWhiteSpace(_accounts.ActiveAgyAccountId) ||
            !_accounts.AgyAccounts.Any(a => a.Id.Equals(_accounts.ActiveAgyAccountId, StringComparison.OrdinalIgnoreCase)))
        {
            _accounts.ActiveAgyAccountId = loaded.ActiveAgyAccountId;
        }

        var loadedCopilotById = loaded.CopilotAccounts.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        _accounts.CopilotAccounts.RemoveAll(a => !loadedCopilotById.ContainsKey(a.Id));
        foreach (var src in loaded.CopilotAccounts)
        {
            var existing = _accounts.CopilotAccounts.FirstOrDefault(a => a.Id.Equals(src.Id, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (!string.IsNullOrWhiteSpace(src.PlanLabel))
                {
                    existing.PlanLabel = src.PlanLabel;
                }
                if (!string.IsNullOrWhiteSpace(src.AccountLogin))
                {
                    existing.AccountLogin = src.AccountLogin;
                }
                if (!string.IsNullOrWhiteSpace(src.Label))
                {
                    existing.Label = src.Label;
                }
                if (!string.IsNullOrWhiteSpace(src.EncryptedPat))
                {
                    existing.EncryptedPat = src.EncryptedPat;
                }
                if (src.LastUsedAt.HasValue && (!existing.LastUsedAt.HasValue || src.LastUsedAt > existing.LastUsedAt))
                {
                    existing.LastUsedAt = src.LastUsedAt;
                }
            }
            else
            {
                _accounts.CopilotAccounts.Add(src);
            }
        }

        if (string.IsNullOrWhiteSpace(_accounts.ActiveCopilotAccountId) ||
            !_accounts.CopilotAccounts.Any(a => a.Id.Equals(_accounts.ActiveCopilotAccountId, StringComparison.OrdinalIgnoreCase)))
        {
            _accounts.ActiveCopilotAccountId = loaded.ActiveCopilotAccountId;
        }
    }

    [RelayCommand]
    private async Task SyncAgyModelsAsync()
    {
        var agyProvider = _providers.FirstOrDefault(p => p.Kind == ProviderKind.AntigravityCli);
        if (agyProvider is null) return;

        var activeAccount = _accounts.GetActiveAgyAccount();
        if (activeAccount is null)
        {
            ShowToast("Add and sign in to an Antigravity CLI account in Settings -> Accounts first.", "warn");
            return;
        }

        try
        {
            var models = await _router.RefreshModelsAsync(agyProvider, CancellationToken.None, activeAccount.Id);
            _store.SaveProviders(_providers);
            MergeAccountsFromStoreInPlace(_store.LoadAccounts(_providers));
            RebuildAccountCollections();
            RefreshAvailableModels();
            ShowToast($"Synced {models.Count} Antigravity CLI models ({activeAccount.DisplayTitle}).", "success");
        }
        catch (Exception ex)
        {
            _log.Error("Agy", "Antigravity model sync failed", ex);
            ShowToast($"Antigravity model sync failed: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private Task RefreshAgyQuotaAsync() => RefreshAgyQuotaAsync(force: true);

    [RelayCommand]
    private Task RefreshLiveQuotasAsync()
        => Task.WhenAll(RefreshAgyQuotaAsync(force: true), RefreshCopilotQuotaAsync(force: true));

    private async Task RefreshAgyQuotaAsync(bool force)
    {
        if (_agyUsage is null) return;
        if (!force && (IsRefreshingAgyQuota || (DateTimeOffset.UtcNow - _lastAgyQuotaRefresh).TotalSeconds < 20)) return;

        var version = Interlocked.Increment(ref _agyQuotaVersion);
        var activeAccount = _accounts.GetActiveAgyAccount();
        if (activeAccount is null || !activeAccount.IsAuthenticated)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _agyQuotaVersion) != version) return;
                IsRefreshingAgyQuota = false;
                AgyQuotaGroups.Clear();
                OnPropertyChanged(nameof(HasAgyQuotaGroups));
                AgyQuotaSummary = activeAccount is null
                    ? "Add an Antigravity account in Settings -> Accounts"
                    : $"Sign in to '{activeAccount.DisplayTitle}' to view live quota";
                NotifyActiveAccountFooterChanged();
            });
            return;
        }

        var targetAccountId = activeAccount.Id;
        IsRefreshingAgyQuota = true;
        _lastAgyQuotaRefresh = DateTimeOffset.UtcNow;
        try
        {
            var quota = await _agyUsage.TryFetchRealtimeQuotaAsync(targetAccountId, _settings.AgyExecutablePath);
            if (quota is null) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Abaikan respons terlambat jika permintaan lebih baru sudah jalan atau akun aktif berganti
                if (Volatile.Read(ref _agyQuotaVersion) != version) return;
                var currentActive = _accounts.GetActiveAgyAccount();
                if (currentActive is null || !currentActive.Id.Equals(targetAccountId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                AgyQuotaGroups.Clear();
                foreach (var grp in quota.Groups)
                {
                    AgyQuotaGroups.Add(AgyQuotaGroupViewModel.FromModel(grp));
                }
                AgyQuotaSummary = quota.PrimarySummary;
                AgyQuotaSource = quota.SourceLabel;

                var changed = false;
                if (!string.IsNullOrWhiteSpace(quota.PlanLabel) &&
                    !quota.PlanLabel.Equals("Antigravity CLI", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(currentActive.PlanLabel, quota.PlanLabel, StringComparison.Ordinal))
                {
                    currentActive.PlanLabel = quota.PlanLabel;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(quota.AccountEmail) &&
                    !string.Equals(currentActive.Email, quota.AccountEmail, StringComparison.Ordinal))
                {
                    currentActive.Email = quota.AccountEmail;
                    changed = true;
                }
                if (changed)
                {
                    _store.SaveAccounts(_accounts);
                    RebuildAccountCollections();
                }

                OnPropertyChanged(nameof(HasAgyQuotaGroups));
                NotifyActiveAccountFooterChanged();
            });
        }
        catch (OperationCanceledException)
        {
            // Abaikan pembatalan normal
        }
        catch (Exception ex)
        {
            _log.Error("Agy", "Failed to refresh Antigravity live quota", ex);
        }
        finally
        {
            if (Volatile.Read(ref _agyQuotaVersion) == version)
            {
                IsRefreshingAgyQuota = false;
            }
        }
    }

    // ==================== GitHub Copilot Multi-Account (PAT) Commands ====================

    [RelayCommand]
    private async Task AddCopilotAccountAsync()
    {
        var pat = NewCopilotAccountPat.Trim();
        if (string.IsNullOrWhiteSpace(pat))
        {
            ShowToast("Paste a GitHub Fine-Grained PAT (github_pat_...) to add a Copilot account.", "warn");
            return;
        }

        var label = string.IsNullOrWhiteSpace(NewCopilotAccountLabel)
            ? $"GitHub {_accounts.CopilotAccounts.Count + 1}"
            : NewCopilotAccountLabel.Trim();

        var profile = new CopilotAccountProfile
        {
            Id = $"gh-{Guid.NewGuid().ToString("N")[..8]}",
            Label = label,
            PlanLabel = "GitHub Copilot",
            EncryptedPat = DpapiSecretStore.Encrypt(pat),
            CreatedAt = DateTimeOffset.UtcNow
        };

        _accounts.CopilotAccounts.Add(profile);
        if (string.IsNullOrWhiteSpace(_accounts.ActiveCopilotAccountId))
        {
            _accounts.ActiveCopilotAccountId = profile.Id;
        }
        _store.SaveAccounts(_accounts);

        NewCopilotAccountLabel = string.Empty;
        NewCopilotAccountPat = string.Empty;
        RebuildAccountCollections();
        ShowToast($"Added GitHub Copilot account '{label}' (PAT encrypted with DPAPI).", "success");

        try
        {
            var createdVm = CopilotAccounts.FirstOrDefault(a => a.Id == profile.Id);
            if (createdVm is not null)
            {
                await TestCopilotAccountAsync(createdVm);
            }
        }
        catch (Exception ex)
        {
            _log.Error("Copilot", $"Failed to test newly added Copilot account '{label}'", ex);
            ShowToast($"Failed to test Copilot account: {ex.Message}", "error");
        }
    }

    private void PersistCopilotAccount(CopilotAccountItemViewModel item, bool showToast, bool refreshQuota)
    {
        item.Profile.Label = string.IsNullOrWhiteSpace(item.Label) ? "GitHub Account" : item.Label.Trim();
        if (!string.IsNullOrWhiteSpace(item.PatInput))
        {
            item.Profile.EncryptedPat = DpapiSecretStore.Encrypt(item.PatInput.Trim());
            item.PatInput = string.Empty;
        }

        _store.SaveAccounts(_accounts);
        item.NotifyPatUpdated();
        item.StatusText = item.HasSavedPat ? "Saved (DPAPI encrypted)" : "Saved (no PAT)";
        item.StatusColorHex = item.HasSavedPat ? "#34d399" : "#fbbf24";
        NotifyActiveAccountFooterChanged();
        if (showToast)
        {
            ShowToast($"Saved Copilot account '{item.Label}'.", "success");
        }

        if (refreshQuota && item.IsActive && item.HasSavedPat)
        {
            FireAndForget(RefreshCopilotQuotaAsync(force: true), nameof(RefreshCopilotQuotaAsync));
        }
    }

    [RelayCommand]
    private void SaveCopilotAccount(CopilotAccountItemViewModel item)
        => PersistCopilotAccount(item, showToast: true, refreshQuota: true);

    [RelayCommand]
    private async Task SetActiveCopilotAccountAsync(CopilotAccountItemViewModel item)
    {
        if (string.Equals(_accounts.ActiveCopilotAccountId, item.Id, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _accounts.ActiveCopilotAccountId = item.Id;
        item.Profile.LastUsedAt = DateTimeOffset.UtcNow;
        _store.SaveAccounts(_accounts);
        RebuildAccountCollections();
        ShowToast($"Active GitHub Copilot account switched to '{item.DisplayTitle}'.", "success");

        try
        {
            await RefreshCopilotQuotaAsync(force: true);
        }
        catch (Exception ex)
        {
            _log.Error("Copilot", $"Failed to refresh quota after switching Copilot account to '{item.DisplayTitle}'", ex);
        }
    }

    [RelayCommand]
    private async Task TestCopilotAccountAsync(CopilotAccountItemViewModel item)
    {
        if (item.IsBusy) return;
        PersistCopilotAccount(item, showToast: false, refreshQuota: false);

        var ghProvider = _providers.FirstOrDefault(p => p.Kind == ProviderKind.GitHubModels);
        if (ghProvider is null) return;

        var targetAccountId = item.Id;
        item.IsBusy = true;
        item.StatusText = "Testing PAT & quota...";
        item.StatusColorHex = "#60a5fa";
        try
        {
            var (ok, msg) = await _router.TestConnectionAsync(ghProvider, CancellationToken.None, targetAccountId);
            var pat = _router.ResolveApiKey(ghProvider, targetAccountId);
            var quota = ok && !string.IsNullOrWhiteSpace(pat) && _copilotQuota is not null
                ? await _copilotQuota.TryFetchRealtimeQuotaAsync(pat)
                : null;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Verifikasi profil masih ada & perbarui instance VM yang aktif di koleksi
                var currentProfile = _accounts.CopilotAccounts.FirstOrDefault(a =>
                    a.Id.Equals(targetAccountId, StringComparison.OrdinalIgnoreCase));
                if (currentProfile is null) return;

                var currentVm = CopilotAccounts.FirstOrDefault(a =>
                    a.Id.Equals(targetAccountId, StringComparison.OrdinalIgnoreCase)) ?? item;

                if (quota is not null)
                {
                    if (!string.IsNullOrWhiteSpace(quota.AccountLogin))
                    {
                        currentProfile.AccountLogin = quota.AccountLogin;
                        currentVm.AccountLogin = quota.AccountLogin;
                    }
                    if (!string.IsNullOrWhiteSpace(quota.PlanLabel))
                    {
                        currentProfile.PlanLabel = quota.PlanLabel;
                        currentVm.PlanLabel = quota.PlanLabel;
                    }
                    _store.SaveAccounts(_accounts);
                    currentVm.NotifyPatUpdated();

                    var activeCopilot = _accounts.GetActiveCopilotAccount();
                    if (activeCopilot is not null &&
                        activeCopilot.Id.Equals(targetAccountId, StringComparison.OrdinalIgnoreCase))
                    {
                        HasCopilotQuota = quota.HasQuota;
                        CopilotPlanLabel = quota.PlanLabel;
                        CopilotCreditsSummary = quota.CreditsSummary;
                        CopilotCreditsPercentText = quota.CreditsPercentText;
                        CopilotCreditsProgressValue = quota.CreditsProgressValue;
                        CopilotQuotaRatio = quota.CreditsRatio;
                        CopilotCreditsDetail = quota.CreditsCountSummary;
                        CopilotResetLabel = quota.ResetLabel;
                        CopilotQuotaSource = quota.SourceLabel;
                    }
                }

                currentVm.StatusText = msg;
                currentVm.StatusColorHex = ok ? "#34d399" : "#f87171";
                NotifyActiveAccountFooterChanged();
                ShowToast($"{currentVm.DisplayTitle}: {msg}", ok ? "success" : "error");
            });
        }
        catch (Exception ex)
        {
            _log.Error("Copilot", $"Connection test failed for Copilot account '{item.DisplayTitle}'", ex);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var currentVm = CopilotAccounts.FirstOrDefault(a =>
                    a.Id.Equals(targetAccountId, StringComparison.OrdinalIgnoreCase)) ?? item;
                currentVm.StatusText = ex.Message;
                currentVm.StatusColorHex = "#f87171";
                ShowToast($"{currentVm.DisplayTitle}: {ex.Message}", "error");
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.IsBusy = false;
                var currentVm = CopilotAccounts.FirstOrDefault(a =>
                    a.Id.Equals(targetAccountId, StringComparison.OrdinalIgnoreCase));
                if (currentVm is not null) currentVm.IsBusy = false;
            });
        }
    }

    [RelayCommand]
    private async Task SyncCopilotModelsAsync()
    {
        var ghProvider = _providers.FirstOrDefault(p => p.Kind == ProviderKind.GitHubModels);
        if (ghProvider is null) return;

        var activeAccount = _accounts.GetActiveCopilotAccount();
        if (activeAccount is null || !activeAccount.HasPat)
        {
            ShowToast("Configure a Fine-Grained PAT for the active Copilot account in Settings -> Accounts first.", "warn");
            return;
        }

        try
        {
            var models = await _router.RefreshModelsAsync(ghProvider, CancellationToken.None, activeAccount.Id);
            _store.SaveProviders(_providers);
            RefreshAvailableModels();
            ShowToast($"Synced {models.Count} GitHub Copilot models ({activeAccount.DisplayTitle}).", "success");
        }
        catch (Exception ex)
        {
            _log.Error("Copilot", "Copilot model sync failed", ex);
            ShowToast($"Copilot model sync failed: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private void RemoveCopilotAccount(CopilotAccountItemViewModel item)
    {
        AskConfirm(
            "Remove Copilot Account",
            $"Remove GitHub Copilot account '{item.DisplayTitle}' and its encrypted PAT?",
            () =>
            {
                _accounts.CopilotAccounts.Remove(item.Profile);
                if (string.Equals(_accounts.ActiveCopilotAccountId, item.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _accounts.ActiveCopilotAccountId = _accounts.CopilotAccounts.FirstOrDefault()?.Id;
                }
                _store.SaveAccounts(_accounts);
                RebuildAccountCollections();
                ShowToast($"Removed Copilot account '{item.DisplayTitle}'.", "info");
                FireAndForget(RefreshCopilotQuotaAsync(force: true), nameof(RefreshCopilotQuotaAsync));
            });
    }
}
