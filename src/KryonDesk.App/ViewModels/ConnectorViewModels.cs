using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Models;

namespace KryonDesk.App.ViewModels;

public sealed partial class ConnectorActionRowViewModel : ObservableObject
{
    private readonly Action<ConnectorActionRowViewModel, ConnectorActionPermission> _onPermissionSelected;

    public string Name { get; }
    public string Title { get; }
    public string Description { get; }
    public ConnectorActionCategory Category { get; }

    [ObservableProperty] private ConnectorActionPermission _permission;

    public string PermissionLabel => Permission switch
    {
        ConnectorActionPermission.Allow => "Allow",
        ConnectorActionPermission.Off => "Off",
        _ => "Ask"
    };

    public IBrush PermissionBrush => Permission switch
    {
        ConnectorActionPermission.Allow => Brush.Parse("#34d399"),
        ConnectorActionPermission.Off => Brush.Parse("#71717a"),
        _ => Brush.Parse("#fbbf24")
    };

    public bool IsAllow => Permission == ConnectorActionPermission.Allow;
    public bool IsAsk => Permission == ConnectorActionPermission.Ask;
    public bool IsOff => Permission == ConnectorActionPermission.Off;

    public ConnectorActionRowViewModel(
        string name,
        string title,
        string description,
        ConnectorActionCategory category,
        ConnectorActionPermission initialPermission,
        Action<ConnectorActionRowViewModel, ConnectorActionPermission> onPermissionSelected)
    {
        Name = name;
        Title = string.IsNullOrWhiteSpace(title) ? name : title;
        Description = description;
        Category = category;
        _permission = initialPermission;
        _onPermissionSelected = onPermissionSelected;
    }

    partial void OnPermissionChanged(ConnectorActionPermission value)
    {
        OnPropertyChanged(nameof(PermissionLabel));
        OnPropertyChanged(nameof(PermissionBrush));
        OnPropertyChanged(nameof(IsAllow));
        OnPropertyChanged(nameof(IsAsk));
        OnPropertyChanged(nameof(IsOff));
    }

    [RelayCommand]
    private void SetAllow() => ApplySelection(ConnectorActionPermission.Allow);

    [RelayCommand]
    private void SetAsk() => ApplySelection(ConnectorActionPermission.Ask);

    [RelayCommand]
    private void SetOff() => ApplySelection(ConnectorActionPermission.Off);

    private void ApplySelection(ConnectorActionPermission next)
    {
        Permission = next;
        _onPermissionSelected(this, next);
    }
}

public sealed partial class ConnectorCardViewModel : ObservableObject
{
    public ConnectorConfig Config { get; }
    public IConnectorProvider? Provider { get; }

    public string Id => Config.Id;
    public string Name => Config.Name;
    public string Handle => Config.Handle;
    public string Description => Config.Description;
    public string MarketplaceGroup => Config.MarketplaceGroup;
    public string IconName => Config.IconName;
    public bool IsInstalled => Config.IsInstalled;
    public bool Enabled => Config.Enabled;
    public bool IsConnected => Config.IsConnected;
    public string ConnectedAccountLabel => Config.ConnectedAccountLabel;
    public string LastStatus => Config.LastStatus;
    public int TotalActions => Provider?.Actions.Count ?? 0;
    public bool IsComingSoon => ConnectorManagerService.IsComingSoon(Config.Kind);
    public bool IsInteractive => !IsComingSoon;
    public double CardOpacity => IsComingSoon ? 0.62 : 1.0;

    public string PrimaryButtonText => IsComingSoon ? "Coming Soon" : (Config.IsInstalled ? "Configure" : "Add");
    public string PrimaryButtonIcon => Config.IsInstalled ? "sliders" : "plus";

    public string StatusBadgeText
    {
        get
        {
            if (IsComingSoon) return "Coming Soon";
            if (!Config.IsInstalled) return "Available";
            if (!Config.Enabled) return "Paused";
            if (!Config.IsConnected)
            {
                return Config.AuthKind switch
                {
                    ConnectorAuthKind.OAuthPkce => "Sign in required",
                    ConnectorAuthKind.ApiToken => "Token required",
                    _ => "Not connected"
                };
            }
            return string.IsNullOrWhiteSpace(Config.ConnectedAccountLabel) ? "Connected" : Config.ConnectedAccountLabel;
        }
    }

    public IBrush StatusBadgeBrush
    {
        get
        {
            if (IsComingSoon) return Brush.Parse("#a78bfa");
            if (!Config.IsInstalled) return Brush.Parse("#9a9aa6");
            if (!Config.Enabled) return Brush.Parse("#71717a");
            return Config.IsConnected ? Brush.Parse("#34d399") : Brush.Parse("#fbbf24");
        }
    }

    public IBrush StatusBadgeBg
    {
        get
        {
            if (IsComingSoon) return Brush.Parse("#1d1a2b");
            if (!Config.IsInstalled) return Brush.Parse("#18181f");
            if (!Config.Enabled) return Brush.Parse("#141418");
            return Config.IsConnected ? Brush.Parse("#0d281f") : Brush.Parse("#291e0b");
        }
    }

    public IBrush IconAccentBrush => Config.Kind switch
    {
        ConnectorKind.GitHub => Brush.Parse("#f3f4f6"),
        ConnectorKind.Cloudflare => Brush.Parse("#fb923c"),
        ConnectorKind.Gmail => Brush.Parse("#f87171"),
        ConnectorKind.GoogleDrive => Brush.Parse("#34d399"),
        ConnectorKind.GoogleDocs => Brush.Parse("#60a5fa"),
        ConnectorKind.GoogleSheets => Brush.Parse("#4ade80"),
        ConnectorKind.OneDrive => Brush.Parse("#38bdf8"),
        _ => Brush.Parse("#a78bfa")
    };

    public ConnectorCardViewModel(ConnectorConfig config, IConnectorProvider? provider)
    {
        Config = config;
        Provider = provider;
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(IsInstalled));
        OnPropertyChanged(nameof(Enabled));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(ConnectedAccountLabel));
        OnPropertyChanged(nameof(LastStatus));
        OnPropertyChanged(nameof(PrimaryButtonText));
        OnPropertyChanged(nameof(PrimaryButtonIcon));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(StatusBadgeBrush));
        OnPropertyChanged(nameof(StatusBadgeBg));
    }
}

// Halaman detail per Connector / Custom MCP dengan accordion Write / delete & Read serta root dropdown Allow / Ask / Off / Custom
public sealed partial class ConnectorDetailViewModel : ObservableObject
{
    private readonly Action<ConnectorActionCategory, ConnectorActionPermission> _onGroupPermissionSelected;
    private readonly Action _onResetPermissions;
    private readonly Action _onUninstall;

    public bool IsBuiltIn { get; }
    public bool IsCustomMcp => !IsBuiltIn;
    public ConnectorConfig? BuiltInConfig { get; }
    public IConnectorProvider? BuiltInProvider { get; }
    public McpPluginConfig? CustomPlugin { get; }

    public string Name => IsBuiltIn ? BuiltInConfig!.Name : CustomPlugin!.Name;
    public string Handle => IsBuiltIn ? BuiltInConfig!.Handle : $"@{CustomPlugin!.Name}";
    public string Description => IsBuiltIn ? BuiltInConfig!.Description : CustomPlugin!.Description;
    public string IconName => IsBuiltIn ? BuiltInConfig!.IconName : "plug";
    public bool IsApiTokenAuth => IsBuiltIn && BuiltInConfig!.AuthKind == ConnectorAuthKind.ApiToken;
    public bool IsOAuthAuth => IsBuiltIn && BuiltInConfig!.AuthKind == ConnectorAuthKind.OAuthPkce;
    public bool IsCloudflare => IsBuiltIn && BuiltInConfig!.Kind == ConnectorKind.Cloudflare;
    public bool IsOneDrive => IsBuiltIn && BuiltInConfig!.Kind == ConnectorKind.OneDrive;
    public bool IsGoogleWorkspace => IsBuiltIn && GoogleOAuthSupport.IsGoogleWorkspaceConnector(BuiltInConfig!.Kind);
    public bool ShowClientSecretField => IsOAuthAuth && !IsOneDrive;
    public bool HasSavedClientSecret => IsBuiltIn && BuiltInConfig!.EncryptedSecrets.TryGetValue("client_secret", out var sec) && !string.IsNullOrWhiteSpace(sec);

    public IBrush IconAccentBrush => IsBuiltIn
        ? BuiltInConfig!.Kind switch
        {
            ConnectorKind.GitHub => Brush.Parse("#f3f4f6"),
            ConnectorKind.Cloudflare => Brush.Parse("#fb923c"),
            ConnectorKind.Gmail => Brush.Parse("#f87171"),
            ConnectorKind.GoogleDrive => Brush.Parse("#34d399"),
            ConnectorKind.GoogleDocs => Brush.Parse("#60a5fa"),
            ConnectorKind.GoogleSheets => Brush.Parse("#4ade80"),
            ConnectorKind.OneDrive => Brush.Parse("#38bdf8"),
            _ => Brush.Parse("#a78bfa")
        }
        : Brush.Parse("#a78bfa");

    public string TokenFieldLabel => BuiltInConfig?.Kind switch
    {
        ConnectorKind.GitHub => "GitHub Personal Access Token (Fine-Grained or Classic PAT)",
        ConnectorKind.Cloudflare => "Cloudflare Scoped API Token",
        _ => "API Token"
    };

    public string TokenFieldPlaceholder => BuiltInConfig?.Kind switch
    {
        ConnectorKind.GitHub => "github_pat_... or ghp_...",
        ConnectorKind.Cloudflare => "Paste Cloudflare API Token...",
        _ => "Paste API token..."
    };

    public string OAuthSetupHint => BuiltInConfig?.Kind switch
    {
        ConnectorKind.OneDrive => "Enter your Microsoft Entra / Azure Application (client) ID (Public client, redirect URI: http://localhost) and click Sign in with Browser.",
        _ => "Enter your Google Cloud Desktop OAuth Client ID once — KryonDesk automatically shares it across Gmail, Google Drive, Google Docs, and Google Sheets."
    };

    public string OAuthRedirectHint => IsOneDrive
        ? "Redirect URI: http://localhost (dynamic port, PKCE public client — no Client Secret needed)"
        : "Redirect URI: http://127.0.0.1 (dynamic port, PKCE) · Shared automatically with Gmail, Drive, Docs & Sheets";

    public string OAuthClientIdPlaceholder => IsOneDrive
        ? "Application (client) ID (GUID)..."
        : "xxxx.apps.googleusercontent.com";

    public string OAuthClientSecretPlaceholder => HasSavedClientSecret
        ? "Saved securely (leave blank to keep)"
        : "Optional (required by some Google Desktop clients)";

    [ObservableProperty] private bool _isConnected;
    public bool CanDisconnect => IsBuiltIn && IsConnected;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string _connectedAccountLabel = string.Empty;

    // Input kredensial (tidak menyimpan plaintext ke disk; hanya dienkripsi DPAPI saat disimpan)
    [ObservableProperty] private string _apiTokenInput = string.Empty;
    [ObservableProperty] private string _accountIdInput = string.Empty;
    [ObservableProperty] private string _oAuthClientIdInput = string.Empty;
    [ObservableProperty] private string _oAuthClientSecretInput = string.Empty;
    [ObservableProperty] private string _manualAccessTokenInput = string.Empty;
    [ObservableProperty] private bool _hasSavedCredentials;
    [ObservableProperty] private bool _isAdvancedAuthExpanded;

    public string AdvancedAuthChevronIcon => IsAdvancedAuthExpanded ? "chevron-up" : "chevron-down";

    // Accordion & root dropdown state
    [ObservableProperty] private bool _isWriteDeleteExpanded = true;
    [ObservableProperty] private bool _isReadExpanded = true;
    [ObservableProperty] private ConnectorGroupPermission _writeDeleteGroupPermission = ConnectorGroupPermission.Ask;
    [ObservableProperty] private ConnectorGroupPermission _readGroupPermission = ConnectorGroupPermission.Allow;

    public ObservableCollection<ConnectorActionRowViewModel> WriteDeleteActions { get; } = [];
    public ObservableCollection<ConnectorActionRowViewModel> ReadActions { get; } = [];

    public int WriteDeleteCount => WriteDeleteActions.Count;
    public int ReadCount => ReadActions.Count;
    public bool HasWriteDeleteActions => WriteDeleteActions.Count > 0;
    public bool HasReadActions => ReadActions.Count > 0;
    public bool HasNoDiscoveredActions => WriteDeleteActions.Count == 0 && ReadActions.Count == 0;

    public string WriteDeleteChevronIcon => IsWriteDeleteExpanded ? "chevron-up" : "chevron-down";
    public string ReadChevronIcon => IsReadExpanded ? "chevron-up" : "chevron-down";

    public string WriteDeleteGroupLabel => FormatGroupLabel(WriteDeleteGroupPermission);
    public string ReadGroupLabel => FormatGroupLabel(ReadGroupPermission);

    public IBrush WriteDeleteGroupBrush => FormatGroupBrush(WriteDeleteGroupPermission);
    public IBrush ReadGroupBrush => FormatGroupBrush(ReadGroupPermission);

    public bool IsWriteDeleteAllow => WriteDeleteGroupPermission == ConnectorGroupPermission.Allow;
    public bool IsWriteDeleteAsk => WriteDeleteGroupPermission == ConnectorGroupPermission.Ask;
    public bool IsWriteDeleteOff => WriteDeleteGroupPermission == ConnectorGroupPermission.Off;

    public bool IsReadAllow => ReadGroupPermission == ConnectorGroupPermission.Allow;
    public bool IsReadAsk => ReadGroupPermission == ConnectorGroupPermission.Ask;
    public bool IsReadOff => ReadGroupPermission == ConnectorGroupPermission.Off;

    public string EnabledToggleText => Enabled ? "Enabled" : "Paused";
    public string ConnectionPillText => IsConnected ? "Connected" : "Not connected";
    public IBrush ConnectionPillBrush => IsConnected ? Brush.Parse("#34d399") : Brush.Parse("#fbbf24");

    public ConnectorDetailViewModel(
        ConnectorConfig config,
        IConnectorProvider provider,
        Action<ConnectorActionRowViewModel, ConnectorActionPermission> onActionPermissionChanged,
        Action<ConnectorActionCategory, ConnectorActionPermission> onGroupPermissionSelected,
        Action onResetPermissions,
        Action onUninstall)
    {
        _onGroupPermissionSelected = onGroupPermissionSelected;
        _onResetPermissions = onResetPermissions;
        _onUninstall = onUninstall;

        IsBuiltIn = true;
        BuiltInConfig = config;
        BuiltInProvider = provider;

        _isConnected = config.IsConnected;
        _enabled = config.Enabled;
        _statusText = config.LastStatus;
        _connectedAccountLabel = config.ConnectedAccountLabel;
        _hasSavedCredentials = config.HasAnySecret;

        if (config.Settings.TryGetValue("account_id", out var accId)) _accountIdInput = accId;
        if (config.Settings.TryGetValue("client_id", out var cid)) _oAuthClientIdInput = cid;

        foreach (var act in provider.Actions)
        {
            var perm = ConnectorPolicyEvaluator.GetEffectivePermission(config, act);
            var row = new ConnectorActionRowViewModel(act.Name, act.Title, act.Description, act.Category, perm, onActionPermissionChanged);
            if (act.Category == ConnectorActionCategory.WriteDelete)
            {
                WriteDeleteActions.Add(row);
            }
            else
            {
                ReadActions.Add(row);
            }
        }

        SyncGroupPermissionsFromModel();
    }

    public ConnectorDetailViewModel(
        McpPluginConfig plugin,
        Action<ConnectorActionRowViewModel, ConnectorActionPermission> onActionPermissionChanged,
        Action<ConnectorActionCategory, ConnectorActionPermission> onGroupPermissionSelected,
        Action onResetPermissions,
        Action onUninstall)
    {
        _onGroupPermissionSelected = onGroupPermissionSelected;
        _onResetPermissions = onResetPermissions;
        _onUninstall = onUninstall;

        IsBuiltIn = false;
        CustomPlugin = plugin;

        _isConnected = plugin.DiscoveredTools.Count > 0;
        _enabled = plugin.Enabled;
        _statusText = plugin.LastStatus;
        _connectedAccountLabel = plugin.Transport == McpTransport.Http ? plugin.EndpointUrl : plugin.Command;

        RebuildCustomMcpActions(onActionPermissionChanged);
        SyncGroupPermissionsFromModel();
    }

    [RelayCommand] private void SetWriteDeleteAllow() => _onGroupPermissionSelected(ConnectorActionCategory.WriteDelete, ConnectorActionPermission.Allow);
    [RelayCommand] private void SetWriteDeleteAsk() => _onGroupPermissionSelected(ConnectorActionCategory.WriteDelete, ConnectorActionPermission.Ask);
    [RelayCommand] private void SetWriteDeleteOff() => _onGroupPermissionSelected(ConnectorActionCategory.WriteDelete, ConnectorActionPermission.Off);
    [RelayCommand] private void SetReadAllow() => _onGroupPermissionSelected(ConnectorActionCategory.Read, ConnectorActionPermission.Allow);
    [RelayCommand] private void SetReadAsk() => _onGroupPermissionSelected(ConnectorActionCategory.Read, ConnectorActionPermission.Ask);
    [RelayCommand] private void SetReadOff() => _onGroupPermissionSelected(ConnectorActionCategory.Read, ConnectorActionPermission.Off);
    [RelayCommand] private void ToggleWriteDeleteExpanded() => IsWriteDeleteExpanded = !IsWriteDeleteExpanded;
    [RelayCommand] private void ToggleReadExpanded() => IsReadExpanded = !IsReadExpanded;
    [RelayCommand] private void ToggleAdvancedAuthExpanded() => IsAdvancedAuthExpanded = !IsAdvancedAuthExpanded;
    [RelayCommand] private void ResetPermissions() => _onResetPermissions();
    [RelayCommand] private void Uninstall() => _onUninstall();

    public void RebuildCustomMcpActions(Action<ConnectorActionRowViewModel, ConnectorActionPermission> onActionPermissionChanged)
    {
        if (CustomPlugin is null) return;
        WriteDeleteActions.Clear();
        ReadActions.Clear();
        foreach (var tool in CustomPlugin.DiscoveredTools)
        {
            var category = ConnectorPolicyEvaluator.ClassifyMcpTool(tool);
            var perm = ConnectorPolicyEvaluator.GetEffectivePermission(CustomPlugin, tool);
            var row = new ConnectorActionRowViewModel(tool.Name, tool.Name, tool.Description, category, perm, onActionPermissionChanged);
            if (category == ConnectorActionCategory.WriteDelete)
            {
                WriteDeleteActions.Add(row);
            }
            else
            {
                ReadActions.Add(row);
            }
        }
        NotifyActionCounts();
        SyncGroupPermissionsFromModel();
    }

    public void SyncGroupPermissionsFromModel()
    {
        if (IsBuiltIn && BuiltInConfig is not null && BuiltInProvider is not null)
        {
            WriteDeleteGroupPermission = ConnectorPolicyEvaluator.GetGroupPermission(BuiltInConfig, BuiltInProvider.Actions, ConnectorActionCategory.WriteDelete);
            ReadGroupPermission = ConnectorPolicyEvaluator.GetGroupPermission(BuiltInConfig, BuiltInProvider.Actions, ConnectorActionCategory.Read);
            foreach (var row in WriteDeleteActions)
            {
                var def = BuiltInProvider.Actions.FirstOrDefault(a => a.Name == row.Name);
                if (def is not null) row.Permission = ConnectorPolicyEvaluator.GetEffectivePermission(BuiltInConfig, def);
            }
            foreach (var row in ReadActions)
            {
                var def = BuiltInProvider.Actions.FirstOrDefault(a => a.Name == row.Name);
                if (def is not null) row.Permission = ConnectorPolicyEvaluator.GetEffectivePermission(BuiltInConfig, def);
            }
            IsConnected = BuiltInConfig.IsConnected;
            Enabled = BuiltInConfig.Enabled;
            StatusText = BuiltInConfig.LastStatus;
            ConnectedAccountLabel = BuiltInConfig.ConnectedAccountLabel;
            HasSavedCredentials = BuiltInConfig.HasAnySecret;
            OnPropertyChanged(nameof(HasSavedClientSecret));
            OnPropertyChanged(nameof(OAuthClientSecretPlaceholder));
        }
        else if (CustomPlugin is not null)
        {
            WriteDeleteGroupPermission = ConnectorPolicyEvaluator.GetGroupPermission(CustomPlugin, ConnectorActionCategory.WriteDelete);
            ReadGroupPermission = ConnectorPolicyEvaluator.GetGroupPermission(CustomPlugin, ConnectorActionCategory.Read);
            foreach (var row in WriteDeleteActions)
            {
                var def = CustomPlugin.DiscoveredTools.FirstOrDefault(t => t.Name == row.Name);
                if (def is not null) row.Permission = ConnectorPolicyEvaluator.GetEffectivePermission(CustomPlugin, def);
            }
            foreach (var row in ReadActions)
            {
                var def = CustomPlugin.DiscoveredTools.FirstOrDefault(t => t.Name == row.Name);
                if (def is not null) row.Permission = ConnectorPolicyEvaluator.GetEffectivePermission(CustomPlugin, def);
            }
            IsConnected = CustomPlugin.DiscoveredTools.Count > 0;
            Enabled = CustomPlugin.Enabled;
            StatusText = CustomPlugin.LastStatus;
        }
    }

    private void NotifyActionCounts()
    {
        OnPropertyChanged(nameof(WriteDeleteCount));
        OnPropertyChanged(nameof(ReadCount));
        OnPropertyChanged(nameof(HasWriteDeleteActions));
        OnPropertyChanged(nameof(HasReadActions));
        OnPropertyChanged(nameof(HasNoDiscoveredActions));
    }

    partial void OnIsWriteDeleteExpandedChanged(bool value) => OnPropertyChanged(nameof(WriteDeleteChevronIcon));
    partial void OnIsReadExpandedChanged(bool value) => OnPropertyChanged(nameof(ReadChevronIcon));
    partial void OnIsAdvancedAuthExpandedChanged(bool value) => OnPropertyChanged(nameof(AdvancedAuthChevronIcon));
    partial void OnEnabledChanged(bool value) => OnPropertyChanged(nameof(EnabledToggleText));
    partial void OnIsConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDisconnect));
        OnPropertyChanged(nameof(ConnectionPillText));
        OnPropertyChanged(nameof(ConnectionPillBrush));
    }

    partial void OnWriteDeleteGroupPermissionChanged(ConnectorGroupPermission value)
    {
        OnPropertyChanged(nameof(WriteDeleteGroupLabel));
        OnPropertyChanged(nameof(WriteDeleteGroupBrush));
        OnPropertyChanged(nameof(IsWriteDeleteAllow));
        OnPropertyChanged(nameof(IsWriteDeleteAsk));
        OnPropertyChanged(nameof(IsWriteDeleteOff));
    }

    partial void OnReadGroupPermissionChanged(ConnectorGroupPermission value)
    {
        OnPropertyChanged(nameof(ReadGroupLabel));
        OnPropertyChanged(nameof(ReadGroupBrush));
        OnPropertyChanged(nameof(IsReadAllow));
        OnPropertyChanged(nameof(IsReadAsk));
        OnPropertyChanged(nameof(IsReadOff));
    }

    private static string FormatGroupLabel(ConnectorGroupPermission perm) => perm switch
    {
        ConnectorGroupPermission.Allow => "Allow",
        ConnectorGroupPermission.Off => "Off",
        ConnectorGroupPermission.Custom => "Custom",
        _ => "Ask"
    };

    private static IBrush FormatGroupBrush(ConnectorGroupPermission perm) => perm switch
    {
        ConnectorGroupPermission.Allow => Brush.Parse("#34d399"),
        ConnectorGroupPermission.Off => Brush.Parse("#71717a"),
        ConnectorGroupPermission.Custom => Brush.Parse("#60a5fa"),
        _ => Brush.Parse("#fbbf24")
    };
}
