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
    // ==================== GitHub Copilot CLI Portable & Quota (%) ====================

    [RelayCommand]
    private async Task RefreshCopilotStatusAsync()
    {
        if (_copilotBinary is null) return;
        try
        {
            var status = await _copilotBinary.DetectAsync();
            var inPath = status.IsInstalled && _copilotBinary.IsDirectoryInWindowsPath(status.ExecutablePath);
            var latestVersion = string.Empty;
            var updateAvailable = false;

            if (status.IsInstalled && status.IsPortable)
            {
                var (okRelease, releaseVer, _) = await _copilotBinary.CheckLatestReleaseVersionAsync();
                if (okRelease && !string.IsNullOrWhiteSpace(releaseVer))
                {
                    latestVersion = releaseVer;
                    updateAvailable = CopilotCliBinaryService.IsNewerVersion(releaseVer, status.Version);
                }
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsCopilotCliInstalled = status.IsInstalled;
                IsCopilotPortableInstalled = status.IsInstalled && status.IsPortable;
                IsCopilotInPath = inPath;
                CopilotLatestVersionText = latestVersion;
                IsCopilotUpdateAvailable = updateAvailable;
                var sourceLabel = string.IsNullOrWhiteSpace(status.SourceLabel)
                    ? (status.IsPortable ? "Portable (data/bin/copilot.exe)" : "System PATH")
                    : status.SourceLabel;
                CopilotCliStatusText = status.IsInstalled
                    ? (updateAvailable
                        ? $"copilot {status.Version} ({sourceLabel}) · v{latestVersion} available"
                        : $"copilot {status.Version} ({sourceLabel})")
                    : "GitHub Copilot CLI (copilot) not installed";
            });
        }
        catch (Exception ex)
        {
            _log.Error("Copilot", "Failed to refresh Copilot CLI status", ex);
        }
    }

    [RelayCommand]
    private Task InstallCopilotCliAsync() => InstallOrUpdateCopilotCliCoreAsync(isUpdate: false);

    [RelayCommand]
    private Task UpdateCopilotCliAsync() => InstallOrUpdateCopilotCliCoreAsync(isUpdate: true);

    private async Task InstallOrUpdateCopilotCliCoreAsync(bool isUpdate)
    {
        if (_copilotBinary is null || IsInstallingCopilotCli) return;
        IsInstallingCopilotCli = true;
        CopilotCliStatusText = isUpdate ? "Updating portable Copilot CLI..." : "Installing portable Copilot CLI...";
        try
        {
            var progress = new Progress<string>(msg => Dispatcher.UIThread.Post(() => CopilotCliStatusText = msg));
            var (ok, message, status) = await _copilotBinary.InstallOrUpdatePortableAsync(progress);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsCopilotCliInstalled = status.IsInstalled;
                IsCopilotPortableInstalled = status.IsInstalled && status.IsPortable;
                IsCopilotUpdateAvailable = false;
                var sourceLabel = string.IsNullOrWhiteSpace(status.SourceLabel)
                    ? "Portable (data/bin/copilot.exe)"
                    : status.SourceLabel;
                CopilotCliStatusText = status.IsInstalled
                    ? $"copilot {status.Version} ({sourceLabel})"
                    : message;
                ShowToast(message, ok ? "success" : "error");
            });
            if (ok)
            {
                await RefreshCopilotStatusAsync();
            }
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                CopilotCliStatusText = $"Install failed: {ex.Message}";
                ShowToast(CopilotCliStatusText, "error");
            });
        }
        finally
        {
            IsInstallingCopilotCli = false;
        }
    }

    [RelayCommand]
    private async Task AddCopilotToPathAsync()
    {
        if (_copilotBinary is null || IsAddingCopilotToPath) return;
        IsAddingCopilotToPath = true;
        try
        {
            var bin = await _copilotBinary.DetectAsync();
            if (!bin.IsInstalled)
            {
                ShowToast("Install GitHub Copilot CLI first before adding it to PATH.", "warn");
                return;
            }

            var (ok, msg) = _copilotBinary.AddToUserPath(bin.ExecutablePath);
            IsCopilotInPath = _copilotBinary.IsDirectoryInWindowsPath(bin.ExecutablePath);
            if (_agyBinary is not null && IsAgyCliInstalled)
            {
                // Jangan turunkan status true jika Agy terpasang di system PATH di luar data/bin
                IsAgyInPath = IsAgyInPath || _agyBinary.IsDirectoryInWindowsPath(_settings.AgyExecutablePath);
            }
            ShowToast(msg, ok ? "success" : "error");
        }
        catch (Exception ex)
        {
            _log.Error("Copilot", "Failed to add Copilot CLI to PATH", ex);
            ShowToast($"Failed to add Copilot CLI to PATH: {ex.Message}", "error");
        }
        finally
        {
            IsAddingCopilotToPath = false;
        }
    }

    public void OnHoverUsageTriggered()
    {
        FireAndForget(RefreshAgyQuotaAsync(force: false), nameof(RefreshAgyQuotaAsync));
        FireAndForget(RefreshCopilotQuotaAsync(force: false), nameof(RefreshCopilotQuotaAsync));
    }

    [RelayCommand]
    private Task RefreshCopilotQuotaAsync() => RefreshCopilotQuotaAsync(force: true);

    private async Task RefreshCopilotQuotaAsync(bool force)
    {
        if (_copilotQuota is null) return;
        if (!force && (IsRefreshingCopilotQuota || (DateTimeOffset.UtcNow - _lastQuotaRefresh).TotalSeconds < 20)) return;

        var version = Interlocked.Increment(ref _copilotQuotaVersion);
        var ghProvider = _providers.FirstOrDefault(p => p.Kind == ProviderKind.GitHubModels);
        var activeCopilot = _accounts.GetActiveCopilotAccount();
        if (ghProvider is null || activeCopilot is null || !activeCopilot.HasPat)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _copilotQuotaVersion) != version) return;
                IsRefreshingCopilotQuota = false;
                HasCopilotQuota = false;
                CopilotPlanLabel = "GitHub Copilot";
                CopilotCreditsSummary = activeCopilot is null
                    ? "Add a Copilot PAT account in Settings -> Accounts"
                    : "Configure Fine-Grained PAT";
                CopilotCreditsPercentText = "-";
                CopilotQuotaRatio = 0;
                CopilotCreditsProgressValue = 0;
                NotifyActiveAccountFooterChanged();
            });
            return;
        }

        var targetAccountId = activeCopilot.Id;
        IsRefreshingCopilotQuota = true;
        _lastQuotaRefresh = DateTimeOffset.UtcNow;
        try
        {
            var pat = _router.ResolveApiKey(ghProvider, targetAccountId);
            var quota = await _copilotQuota.TryFetchRealtimeQuotaAsync(pat);
            if (quota is null) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Abaikan respons terlambat jika permintaan lebih baru sudah jalan atau akun aktif berganti
                if (Volatile.Read(ref _copilotQuotaVersion) != version) return;
                var currentActive = _accounts.GetActiveCopilotAccount();
                if (currentActive is null || !currentActive.Id.Equals(targetAccountId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                HasCopilotQuota = quota.HasQuota;
                CopilotPlanLabel = quota.PlanLabel;
                CopilotCreditsSummary = quota.CreditsSummary;
                CopilotCreditsPercentText = quota.CreditsPercentText;
                CopilotCreditsProgressValue = quota.CreditsProgressValue;
                CopilotQuotaRatio = quota.CreditsRatio;
                CopilotCreditsDetail = quota.CreditsCountSummary;
                CopilotResetLabel = quota.ResetLabel;
                CopilotQuotaSource = quota.SourceLabel;

                var changed = false;
                if (!string.IsNullOrWhiteSpace(quota.AccountLogin) &&
                    !string.Equals(currentActive.AccountLogin, quota.AccountLogin, StringComparison.Ordinal))
                {
                    currentActive.AccountLogin = quota.AccountLogin;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(quota.PlanLabel) &&
                    !string.Equals(currentActive.PlanLabel, quota.PlanLabel, StringComparison.Ordinal))
                {
                    currentActive.PlanLabel = quota.PlanLabel;
                    changed = true;
                }
                if (changed)
                {
                    _store.SaveAccounts(_accounts);
                    RebuildAccountCollections();
                }
                else
                {
                    NotifyActiveAccountFooterChanged();
                }
            });
        }
        catch (Exception ex)
        {
            _log.Error("Copilot", "Failed to refresh Copilot quota", ex);
        }
        finally
        {
            if (Volatile.Read(ref _copilotQuotaVersion) == version)
            {
                IsRefreshingCopilotQuota = false;
            }
        }
    }

}
