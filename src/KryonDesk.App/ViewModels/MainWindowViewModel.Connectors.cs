using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;

namespace KryonDesk.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ConnectorManagerService? _connectorManager;
    private List<ConnectorConfig> _connectors = [];
    private CancellationTokenSource? _connectorOAuthCts;
    private int _connectorLifecycleVersion;

    [ObservableProperty] private string _pluginsTab = "Marketplace"; // Marketplace | Installed
    [ObservableProperty] private string _pluginsSearchQuery = string.Empty;
    [ObservableProperty] private ConnectorDetailViewModel? _selectedConnectorDetail;
    [ObservableProperty] private bool _isConnectorBusy;
    [ObservableProperty] private bool _isCustomMcpFormVisible;

    public ObservableCollection<ConnectorCardViewModel> MarketplaceConnectors { get; } = [];
    public ObservableCollection<ConnectorCardViewModel> InstalledConnectors { get; } = [];

    public bool IsConnectorDetailOpen => SelectedConnectorDetail is not null;
    public bool IsPluginsMarketplaceTab => PluginsTab == "Marketplace";
    public bool IsPluginsInstalledTab => PluginsTab == "Installed";
    public bool HasInstalledConnectors => InstalledConnectors.Count > 0;
    public bool HasCustomMcpPlugins => PluginsList.Count > 0;

    public IBrush MarketplaceTabBg => IsPluginsMarketplaceTab ? Brush.Parse("#24242d") : Brushes.Transparent;
    public IBrush InstalledTabBg => IsPluginsInstalledTab ? Brush.Parse("#24242d") : Brushes.Transparent;
    public IBrush MarketplaceTabFg => IsPluginsMarketplaceTab ? Brush.Parse("#f3f4f6") : Brush.Parse("#9a9aa6");
    public IBrush InstalledTabFg => IsPluginsInstalledTab ? Brush.Parse("#f3f4f6") : Brush.Parse("#9a9aa6");

    partial void OnPluginsTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsPluginsMarketplaceTab));
        OnPropertyChanged(nameof(IsPluginsInstalledTab));
        OnPropertyChanged(nameof(MarketplaceTabBg));
        OnPropertyChanged(nameof(InstalledTabBg));
        OnPropertyChanged(nameof(MarketplaceTabFg));
        OnPropertyChanged(nameof(InstalledTabFg));
    }

    partial void OnPluginsSearchQueryChanged(string value)
    {
        RefreshConnectorCollections();
        ReloadAuxCollections();
    }

    partial void OnSelectedConnectorDetailChanged(ConnectorDetailViewModel? value)
    {
        OnPropertyChanged(nameof(IsConnectorDetailOpen));
    }

    private void InitializeConnectors()
    {
        _connectors = _connectorManager?.LoadCatalogWithState() ?? [];
        RefreshConnectorCollections();
    }

    private List<ConnectorConfig> GetActiveConnectorsSnapshot()
        => [.. _connectors.Where(c => !ConnectorManagerService.IsComingSoon(c.Kind) && c.IsInstalled && c.Enabled && c.IsConnected)];

    private void RefreshConnectorCollections()
    {
        var query = (PluginsSearchQuery ?? string.Empty).Trim();

        MarketplaceConnectors.Clear();
        InstalledConnectors.Clear();

        foreach (var cfg in _connectors)
        {
            var provider = _connectorManager?.GetProvider(cfg.Kind);
            var card = new ConnectorCardViewModel(cfg, provider);

            var matches = string.IsNullOrEmpty(query) ||
                          cfg.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                          cfg.Handle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                          cfg.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                          cfg.MarketplaceGroup.Contains(query, StringComparison.OrdinalIgnoreCase);

            if (matches)
            {
                MarketplaceConnectors.Add(card);
            }

            if (cfg.IsInstalled && !card.IsComingSoon && matches)
            {
                InstalledConnectors.Add(card);
            }
        }

        OnPropertyChanged(nameof(HasInstalledConnectors));
        OnPropertyChanged(nameof(HasCustomMcpPlugins));
        OnPropertyChanged(nameof(EnabledPluginsCount));
    }

    private void PersistConnectors()
    {
        _connectorManager?.SaveAll(_connectors);
        RefreshConnectorCollections();
        SelectedConnectorDetail?.SyncGroupPermissionsFromModel();
    }

    [RelayCommand]
    private void SetPluginsTab(string tab)
    {
        if (string.IsNullOrWhiteSpace(tab)) return;
        CancelActiveConnectorOperation();
        PluginsTab = tab;
        SelectedConnectorDetail = null;
    }

    [RelayCommand]
    private void ToggleCustomMcpForm()
    {
        IsCustomMcpFormVisible = !IsCustomMcpFormVisible;
    }

    [RelayCommand]
    private void OpenConnectorDetail(ConnectorCardViewModel? card)
    {
        if (card is null || card.Provider is null || card.IsComingSoon) return;

        var changed = false;
        if (!card.Config.IsInstalled)
        {
            card.Config.IsInstalled = true;
            card.Config.Enabled = true;
            changed = true;
        }

        if (ConnectorManagerService.ApplySharedGoogleOAuthIfMissing(_connectors, card.Config))
        {
            changed = true;
        }

        if (changed)
        {
            PersistConnectors();
        }

        SelectedConnectorDetail = new ConnectorDetailViewModel(
            card.Config,
            card.Provider,
            OnDetailActionPermissionChanged,
            ApplyDetailGroupPermission,
            ResetDetailPermissions,
            UninstallSelectedConnector);
    }

    [RelayCommand]
    private void OpenCustomMcpDetail(McpPluginConfig? plugin)
    {
        if (plugin is null) return;
        SelectedConnectorDetail = new ConnectorDetailViewModel(
            plugin,
            OnDetailActionPermissionChanged,
            ApplyDetailGroupPermission,
            ResetDetailPermissions,
            UninstallSelectedConnector);
    }

    [RelayCommand]
    private void CloseConnectorDetail()
    {
        CancelActiveConnectorOperation();
        SelectedConnectorDetail = null;
        RefreshConnectorCollections();
    }

    [RelayCommand]
    private void ToggleConnectorCardEnabled(ConnectorCardViewModel? card)
    {
        if (card is null || card.IsComingSoon) return;
        card.Config.Enabled = !card.Config.Enabled;
        PersistConnectors();
    }

    [RelayCommand]
    private void ToggleSelectedConnectorEnabled()
    {
        var detail = SelectedConnectorDetail;
        if (detail is null) return;

        if (detail.IsBuiltIn && detail.BuiltInConfig is not null)
        {
            detail.BuiltInConfig.Enabled = !detail.BuiltInConfig.Enabled;
            PersistConnectors();
        }
        else if (detail.CustomPlugin is not null)
        {
            detail.CustomPlugin.Enabled = !detail.CustomPlugin.Enabled;
            _store.SavePlugins(_plugins);
            ReloadAuxCollections();
            detail.SyncGroupPermissionsFromModel();
        }
    }

    [RelayCommand]
    private void ToggleDetailWriteDeleteExpanded()
    {
        if (SelectedConnectorDetail is not null)
        {
            SelectedConnectorDetail.IsWriteDeleteExpanded = !SelectedConnectorDetail.IsWriteDeleteExpanded;
        }
    }

    [RelayCommand]
    private void ToggleDetailReadExpanded()
    {
        if (SelectedConnectorDetail is not null)
        {
            SelectedConnectorDetail.IsReadExpanded = !SelectedConnectorDetail.IsReadExpanded;
        }
    }

    private void ApplyDetailGroupPermission(ConnectorActionCategory category, ConnectorActionPermission perm)
    {
        var detail = SelectedConnectorDetail;
        if (detail is null) return;

        if (detail.IsBuiltIn && detail.BuiltInConfig is not null && detail.BuiltInProvider is not null)
        {
            ConnectorPolicyEvaluator.SetGroupPermission(detail.BuiltInConfig, detail.BuiltInProvider.Actions, category, perm);
            PersistConnectors();
        }
        else if (detail.CustomPlugin is not null)
        {
            ConnectorPolicyEvaluator.SetGroupPermission(detail.CustomPlugin, category, perm);
            _store.SavePlugins(_plugins);
            detail.SyncGroupPermissionsFromModel();
        }
    }

    [RelayCommand]
    private void SetDetailGroupPermission(string? param)
    {
        if (string.IsNullOrWhiteSpace(param)) return;
        var parts = param.Split(':');
        if (parts.Length != 2) return;

        var category = parts[0].Equals("Read", StringComparison.OrdinalIgnoreCase)
            ? ConnectorActionCategory.Read
            : ConnectorActionCategory.WriteDelete;

        var perm = parts[1].ToLowerInvariant() switch
        {
            "allow" => ConnectorActionPermission.Allow,
            "off" => ConnectorActionPermission.Off,
            _ => ConnectorActionPermission.Ask
        };

        ApplyDetailGroupPermission(category, perm);
    }

    private void OnDetailActionPermissionChanged(ConnectorActionRowViewModel row, ConnectorActionPermission next)
    {
        var detail = SelectedConnectorDetail;
        if (detail is null) return;

        if (detail.IsBuiltIn && detail.BuiltInConfig is not null && detail.BuiltInProvider is not null)
        {
            var actionDef = detail.BuiltInProvider.Actions.FirstOrDefault(a => a.Name == row.Name);
            if (actionDef is null) return;
            ConnectorPolicyEvaluator.SetActionPermission(detail.BuiltInConfig, detail.BuiltInProvider.Actions, actionDef, next);
            PersistConnectors();
        }
        else if (detail.CustomPlugin is not null)
        {
            var toolDef = detail.CustomPlugin.DiscoveredTools.FirstOrDefault(t => t.Name == row.Name);
            if (toolDef is null) return;
            ConnectorPolicyEvaluator.SetActionPermission(detail.CustomPlugin, toolDef, next);
            _store.SavePlugins(_plugins);
            detail.SyncGroupPermissionsFromModel();
        }
    }

    [RelayCommand]
    private void ResetDetailPermissions()
    {
        var detail = SelectedConnectorDetail;
        if (detail is null) return;

        if (detail.IsBuiltIn && detail.BuiltInConfig is not null && detail.BuiltInProvider is not null)
        {
            ConnectorPolicyEvaluator.SetGroupPermission(detail.BuiltInConfig, detail.BuiltInProvider.Actions, ConnectorActionCategory.Read, ConnectorActionPermission.Allow);
            ConnectorPolicyEvaluator.SetGroupPermission(detail.BuiltInConfig, detail.BuiltInProvider.Actions, ConnectorActionCategory.WriteDelete, ConnectorActionPermission.Ask);
            PersistConnectors();
            ShowToast($"Reset permissions for {detail.Name} to defaults (Read: Allow, Write / delete: Ask).", "info");
        }
        else if (detail.CustomPlugin is not null)
        {
            ConnectorPolicyEvaluator.SetGroupPermission(detail.CustomPlugin, ConnectorActionCategory.Read, ConnectorActionPermission.Allow);
            ConnectorPolicyEvaluator.SetGroupPermission(detail.CustomPlugin, ConnectorActionCategory.WriteDelete, ConnectorActionPermission.Ask);
            _store.SavePlugins(_plugins);
            detail.SyncGroupPermissionsFromModel();
            ShowToast($"Reset permissions for {detail.Name} to defaults.", "info");
        }
    }

    private void CancelActiveConnectorOperation()
    {
        var cts = Interlocked.Exchange(ref _connectorOAuthCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        IsConnectorBusy = false;
    }

    private bool IsConnectorStillInstalled(ConnectorConfig cfg)
        => cfg.IsInstalled && _connectors.Any(c => ReferenceEquals(c, cfg));

    private static ConnectorConfig CloneConnectorForAsyncOp(ConnectorConfig source) => new()
    {
        Id = source.Id,
        Kind = source.Kind,
        Name = source.Name,
        Handle = source.Handle,
        Description = source.Description,
        MarketplaceGroup = source.MarketplaceGroup,
        IconName = source.IconName,
        AuthKind = source.AuthKind,
        IsInstalled = source.IsInstalled,
        Enabled = source.Enabled,
        IsConnected = source.IsConnected,
        ConnectedAccountLabel = source.ConnectedAccountLabel,
        LastStatus = source.LastStatus,
        EncryptedSecrets = new Dictionary<string, string>(source.EncryptedSecrets, StringComparer.OrdinalIgnoreCase),
        Settings = new Dictionary<string, string>(source.Settings, StringComparer.OrdinalIgnoreCase),
        ReadGroupDefault = source.ReadGroupDefault,
        WriteDeleteGroupDefault = source.WriteDeleteGroupDefault,
        ActionOverrides = new Dictionary<string, ConnectorActionPermission>(source.ActionOverrides, StringComparer.OrdinalIgnoreCase)
    };

    private static void ApplyConnectorAsyncResult(ConnectorConfig target, ConnectorConfig workingCopy)
    {
        target.EncryptedSecrets.Clear();
        foreach (var kv in workingCopy.EncryptedSecrets)
        {
            target.EncryptedSecrets[kv.Key] = kv.Value;
        }

        target.Settings.Clear();
        foreach (var kv in workingCopy.Settings)
        {
            target.Settings[kv.Key] = kv.Value;
        }

        target.IsConnected = workingCopy.IsConnected;
        target.ConnectedAccountLabel = workingCopy.ConnectedAccountLabel;
        target.LastStatus = workingCopy.LastStatus;
    }

    [RelayCommand]
    private async Task SaveAndTestConnectorAsync()
    {
        var detail = SelectedConnectorDetail;
        if (detail is null || !detail.IsBuiltIn || detail.BuiltInConfig is null || _connectorManager is null || IsConnectorBusy)
        {
            return;
        }

        var cfg = detail.BuiltInConfig;
        cfg.IsInstalled = true;
        var lifecycleVersion = Volatile.Read(ref _connectorLifecycleVersion);

        // Gunakan salinan kerja agar Uninstall/Disconnect saat await tidak tertimpa kembali oleh hasil async terlambat
        var workingCopy = CloneConnectorForAsyncOp(cfg);
        var hasNewApiToken = false;
        var hasNewOAuthSecret = false;
        var hasNewManualToken = false;

        if (detail.IsApiTokenAuth)
        {
            if (!string.IsNullOrWhiteSpace(detail.ApiTokenInput))
            {
                workingCopy.EncryptedSecrets["token"] = DpapiSecretStore.Encrypt(detail.ApiTokenInput.Trim());
                hasNewApiToken = true;
            }
            if (detail.IsCloudflare)
            {
                workingCopy.Settings["account_id"] = detail.AccountIdInput.Trim();
            }
        }
        else if (detail.IsOAuthAuth)
        {
            if (!string.IsNullOrWhiteSpace(detail.OAuthClientIdInput))
            {
                workingCopy.Settings["client_id"] = detail.OAuthClientIdInput.Trim();
            }
            if (!string.IsNullOrWhiteSpace(detail.OAuthClientSecretInput))
            {
                workingCopy.EncryptedSecrets["client_secret"] = DpapiSecretStore.Encrypt(detail.OAuthClientSecretInput.Trim());
                hasNewOAuthSecret = true;
            }
            if (!string.IsNullOrWhiteSpace(detail.ManualAccessTokenInput))
            {
                workingCopy.EncryptedSecrets["access_token"] = DpapiSecretStore.Encrypt(detail.ManualAccessTokenInput.Trim());
                workingCopy.Settings.Remove("token_expires_utc");
                hasNewManualToken = true;
            }
        }

        using var opCts = new CancellationTokenSource();
        _connectorOAuthCts = opCts;
        IsConnectorBusy = true;
        try
        {
            var test = await _connectorManager.TestConnectionAsync(workingCopy, opCts.Token);

            // Pastikan connector masih terpasang dan belum di-uninstall/disconnect selama pengujian berlangsung
            if (opCts.IsCancellationRequested ||
                Volatile.Read(ref _connectorLifecycleVersion) != lifecycleVersion ||
                !IsConnectorStillInstalled(cfg))
            {
                return;
            }

            ApplyConnectorAsyncResult(cfg, workingCopy);
            if (hasNewApiToken) detail.ApiTokenInput = string.Empty;
            if (hasNewOAuthSecret) detail.OAuthClientSecretInput = string.Empty;
            if (hasNewManualToken) detail.ManualAccessTokenInput = string.Empty;
            if (detail.IsOAuthAuth)
            {
                ConnectorManagerService.SyncSharedGoogleOAuthCredentials(_connectors, cfg);
            }

            PersistConnectors();
            ShowToast($"{cfg.Name}: {test.Message}", test.Success ? "success" : "error");
        }
        catch (OperationCanceledException)
        {
            // Pengujian dibatalkan karena connector dihapus atau diputus
        }
        catch (Exception ex)
        {
            _log.Error("Connectors", $"Failed to save/test connector '{cfg.Name}'", ex);
            ShowToast($"{cfg.Name}: {ex.Message}", "error");
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _connectorOAuthCts, null, opCts), opCts))
            {
                IsConnectorBusy = false;
            }
        }
    }

    [RelayCommand]
    private async Task ConnectConnectorOAuthAsync()
    {
        var detail = SelectedConnectorDetail;
        if (detail is null || !detail.IsBuiltIn || detail.BuiltInConfig is null || _connectorManager is null || IsConnectorBusy)
        {
            return;
        }

        var clientId = detail.OAuthClientIdInput.Trim();
        if (string.IsNullOrWhiteSpace(clientId))
        {
            ShowToast("Enter your OAuth Client ID first.", "warn");
            return;
        }

        var cfg = detail.BuiltInConfig;
        var clientSecret = detail.ShowClientSecretField
            ? (!string.IsNullOrWhiteSpace(detail.OAuthClientSecretInput)
                ? detail.OAuthClientSecretInput.Trim()
                : OAuthPkceHelper.GetDecryptedSecret(cfg, "client_secret"))
            : null;

        var lifecycleVersion = Volatile.Read(ref _connectorLifecycleVersion);
        var workingCopy = CloneConnectorForAsyncOp(cfg);

        using var opCts = new CancellationTokenSource();
        _connectorOAuthCts = opCts;
        IsConnectorBusy = true;
        try
        {
            ShowToast($"Opening browser to sign in to {detail.Name}...", "info");
            var res = await _connectorManager.ConnectWithOAuthPkceAsync(workingCopy, clientId, clientSecret, opCts.Token);

            // Verifikasi connector masih terpasang sebelum menyimpan token OAuth dan memperbarui status
            if (opCts.IsCancellationRequested ||
                Volatile.Read(ref _connectorLifecycleVersion) != lifecycleVersion ||
                !IsConnectorStillInstalled(cfg))
            {
                return;
            }

            ApplyConnectorAsyncResult(cfg, workingCopy);
            detail.OAuthClientSecretInput = string.Empty;
            ConnectorManagerService.SyncSharedGoogleOAuthCredentials(_connectors, cfg);
            PersistConnectors();
            ShowToast($"{cfg.Name}: {res.Message}", res.Success ? "success" : "error");
        }
        catch (OperationCanceledException)
        {
            // Alur OAuth dibatalkan karena connector dihapus atau diputus
        }
        catch (Exception ex)
        {
            _log.Error("Connectors", $"OAuth connection failed for connector '{cfg.Name}'", ex);
            ShowToast($"{cfg.Name}: {ex.Message}", "error");
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _connectorOAuthCts, null, opCts), opCts))
            {
                IsConnectorBusy = false;
            }
        }
    }

    [RelayCommand]
    private void DisconnectSelectedConnector()
    {
        var detail = SelectedConnectorDetail;
        if (detail is null || !detail.IsBuiltIn || detail.BuiltInConfig is null) return;

        Interlocked.Increment(ref _connectorLifecycleVersion);
        CancelActiveConnectorOperation();

        var cfg = detail.BuiltInConfig;
        cfg.EncryptedSecrets.Remove("token");
        cfg.EncryptedSecrets.Remove("access_token");
        cfg.EncryptedSecrets.Remove("refresh_token");
        cfg.Settings.Remove("token_expires_utc");
        cfg.IsConnected = false;
        cfg.ConnectedAccountLabel = string.Empty;
        cfg.LastStatus = "Disconnected";
        PersistConnectors();
        ShowToast($"Disconnected {cfg.Name}.", "info");
    }

    [RelayCommand]
    private void UninstallSelectedConnector()
    {
        var detail = SelectedConnectorDetail;
        if (detail is null) return;

        if (detail.IsBuiltIn && detail.BuiltInConfig is not null)
        {
            // Batalkan alur OAuth/Test yang sedang berjalan sebelum menghapus connector
            Interlocked.Increment(ref _connectorLifecycleVersion);
            CancelActiveConnectorOperation();

            var cfg = detail.BuiltInConfig;
            cfg.EncryptedSecrets.Clear();
            cfg.Settings.Remove("token_expires_utc");
            cfg.IsInstalled = false;
            cfg.IsConnected = false;
            cfg.ConnectedAccountLabel = string.Empty;
            cfg.LastStatus = "Not connected";
            SelectedConnectorDetail = null;
            PersistConnectors();
            ShowToast($"Removed {cfg.Name} from Installed Connectors.", "info");
        }
        else if (detail.CustomPlugin is not null)
        {
            var plugin = detail.CustomPlugin;
            SelectedConnectorDetail = null;
            DeletePlugin(plugin);
        }
    }

    [RelayCommand]
    private async Task RediscoverSelectedCustomMcpAsync()
    {
        var detail = SelectedConnectorDetail;
        if (detail is null || !detail.IsCustomMcp || detail.CustomPlugin is null || IsConnectorBusy) return;

        IsConnectorBusy = true;
        try
        {
            await TestPluginAsync(detail.CustomPlugin);
            detail.RebuildCustomMcpActions(OnDetailActionPermissionChanged);
        }
        catch (Exception ex)
        {
            _log.Error("Connectors", $"Failed to rediscover tools for MCP plugin '{detail.Name}'", ex);
            ShowToast($"{detail.Name}: {ex.Message}", "error");
        }
        finally
        {
            IsConnectorBusy = false;
        }
    }
}
