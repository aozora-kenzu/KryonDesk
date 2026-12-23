using System.Text.Json.Nodes;
using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;

namespace KryonDesk.Core.Connectors;

public sealed record ExposedConnectorTool(
    string FullToolName,
    ConnectorConfig Config,
    IConnectorProvider Provider,
    ConnectorActionDefinition Action,
    ConnectorActionPermission EffectivePermission);

public sealed record ConnectorApprovalRequest(
    string ConnectorId,
    string ConnectorName,
    string ActionName,
    string ActionTitle,
    string ArgumentsJson);

// Manajer pusat Built-in Connectors:
// - Menggabungkan katalog bawaan dengan state portable data/connectors.json
// - Mengekspos tool sesuai aturan Allow / Ask / Off (Off disembunyikan)
// - Menegakkan Ask secara independen dari mode Composer (walau Composer sedang di Turbo)
public sealed class ConnectorManagerService
{
    private readonly HttpClient _http;
    private readonly WorkspaceStore _store;
    private readonly Dictionary<ConnectorKind, IConnectorProvider> _providers;
    private readonly List<IConnectorProvider> _orderedProviders;

    public ConnectorManagerService(
        HttpClient http,
        WorkspaceStore store,
        IEnumerable<IConnectorProvider>? customProviders = null)
    {
        _http = http;
        _store = store;

        _orderedProviders = customProviders is not null
            ? [.. customProviders]
            :
            [
                new GitHubConnectorProvider(http),
                new CloudflareConnectorProvider(http),
                new GmailConnectorProvider(http),
                new GoogleDriveConnectorProvider(http),
                new GoogleDocsConnectorProvider(http),
                new GoogleSheetsConnectorProvider(http),
                new OneDriveConnectorProvider(http)
            ];

        _providers = _orderedProviders.ToDictionary(p => p.Kind);
    }

    public IReadOnlyList<IConnectorProvider> Providers => _orderedProviders;

    public IConnectorProvider? GetProvider(ConnectorKind kind)
        => _providers.TryGetValue(kind, out var p) ? p : null;

    public List<ConnectorConfig> LoadCatalogWithState()
    {
        var saved = _store.LoadConnectors();
        var byKind = saved
            .GroupBy(c => c.Kind)
            .ToDictionary(g => g.Key, g => g.First());

        var result = new List<ConnectorConfig>(_orderedProviders.Count);
        foreach (var provider in _orderedProviders)
        {
            if (byKind.TryGetValue(provider.Kind, out var existing))
            {
                existing.Id = string.IsNullOrWhiteSpace(existing.Id) ? provider.DefaultId : existing.Id;
                existing.Name = provider.Name;
                existing.Handle = provider.Handle;
                existing.Description = provider.Description;
                existing.MarketplaceGroup = provider.MarketplaceGroup;
                existing.IconName = provider.IconName;
                existing.AuthKind = provider.AuthKind;
                result.Add(existing);
            }
            else
            {
                result.Add(CreateDefaultConfig(provider));
            }
        }

        return result;
    }

    public void SaveAll(List<ConnectorConfig> connectors)
        => _store.SaveConnectors(connectors);

    public static ConnectorConfig CreateDefaultConfig(IConnectorProvider provider) => new()
    {
        Id = provider.DefaultId,
        Kind = provider.Kind,
        Name = provider.Name,
        Handle = provider.Handle,
        Description = provider.Description,
        MarketplaceGroup = provider.MarketplaceGroup,
        IconName = provider.IconName,
        AuthKind = provider.AuthKind,
        IsInstalled = false,
        Enabled = true,
        IsConnected = false,
        LastStatus = "Not connected",
        ReadGroupDefault = ConnectorActionPermission.Allow,
        WriteDeleteGroupDefault = ConnectorActionPermission.Ask
    };

    public static string BuildToolName(string connectorId, string actionName)
    {
        var safeConn = SanitizeToolToken(connectorId);
        var safeAction = SanitizeToolToken(actionName);
        return $"conn_{safeConn}__{safeAction}";
    }

    public List<ExposedConnectorTool> GetExposedTools(IEnumerable<ConnectorConfig> connectors)
    {
        var list = new List<ExposedConnectorTool>();
        foreach (var cfg in connectors)
        {
            if (!cfg.IsInstalled || !cfg.Enabled || !cfg.IsConnected)
            {
                continue;
            }

            if (!_providers.TryGetValue(cfg.Kind, out var provider))
            {
                continue;
            }

            foreach (var action in provider.Actions)
            {
                var perm = ConnectorPolicyEvaluator.GetEffectivePermission(cfg, action);
                if (!ConnectorPolicyEvaluator.ShouldExposeTool(perm))
                {
                    continue;
                }

                list.Add(new ExposedConnectorTool(
                    BuildToolName(cfg.Id, action.Name),
                    cfg,
                    provider,
                    action,
                    perm));
            }
        }

        return list;
    }

    public async Task<ConnectorTestResult> ConnectWithOAuthPkceAsync(
        ConnectorConfig config,
        string clientId,
        string? clientSecret,
        CancellationToken cancellationToken = default)
    {
        var endpoints = GetOAuthEndpoints(config.Kind);
        if (endpoints is null)
        {
            return new ConnectorTestResult(false, string.Empty, $"Connector '{config.Name}' does not use OAuth2 PKCE.");
        }

        config.Settings["client_id"] = clientId.Trim();
        if (!string.IsNullOrWhiteSpace(clientSecret))
        {
            config.EncryptedSecrets["client_secret"] = Security.DpapiSecretStore.Encrypt(clientSecret.Trim());
        }

        var tokenRes = await OAuthPkceHelper.AuthorizeInteractiveAsync(_http, endpoints, clientId, clientSecret, cancellationToken);
        if (!tokenRes.Success)
        {
            config.LastStatus = tokenRes.ErrorMessage;
            return new ConnectorTestResult(false, string.Empty, tokenRes.ErrorMessage);
        }

        OAuthPkceHelper.SaveTokensToConfig(config, tokenRes);
        var test = await TestConnectionAsync(config, cancellationToken);
        config.IsInstalled = true;
        config.IsConnected = test.Success;
        config.ConnectedAccountLabel = test.AccountLabel;
        config.LastStatus = test.Message;
        return test;
    }

    public async Task<ConnectorTestResult> TestConnectionAsync(ConnectorConfig config, CancellationToken cancellationToken = default)
    {
        if (!_providers.TryGetValue(config.Kind, out var provider))
        {
            return new ConnectorTestResult(false, string.Empty, $"No provider registered for {config.Kind}.");
        }

        var result = await provider.TestConnectionAsync(config, cancellationToken);
        config.IsConnected = result.Success;
        if (result.Success && !string.IsNullOrWhiteSpace(result.AccountLabel))
        {
            config.ConnectedAccountLabel = result.AccountLabel;
        }
        config.LastStatus = result.Message;
        return result;
    }

    // Eksekusi tool connector dengan penegakan izin independen dari Composer mode
    public async Task<ConnectorExecutionResult> ExecuteExposedToolAsync(
        ExposedConnectorTool tool,
        string argumentsJson,
        Func<ConnectorApprovalRequest, CancellationToken, Task<bool>>? onApprovalRequested,
        CancellationToken cancellationToken = default)
    {
        // Re-evaluasi izin terbaru secara dinamis agar perubahan user langsung berlaku
        var effectivePermission = ConnectorPolicyEvaluator.GetEffectivePermission(tool.Config, tool.Action);
        if (!ConnectorPolicyEvaluator.ShouldExposeTool(effectivePermission))
        {
            return new ConnectorExecutionResult(true, $"Action '{tool.Action.Name}' on connector '{tool.Config.Name}' is turned Off.");
        }

        if (ConnectorPolicyEvaluator.RequiresUserApproval(effectivePermission))
        {
            if (onApprovalRequested is null)
            {
                return new ConnectorExecutionResult(true, $"Action '{tool.Action.Name}' on connector '{tool.Config.Name}' requires user approval, but no approval handler is available.");
            }

            var req = new ConnectorApprovalRequest(
                tool.Config.Id,
                tool.Config.Name,
                tool.Action.Name,
                tool.Action.Title,
                string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);

            var approved = await onApprovalRequested(req, cancellationToken);
            if (!approved)
            {
                return new ConnectorExecutionResult(true, $"User denied connector action '{tool.Config.Name}.{tool.Action.Name}'.");
            }
        }

        JsonObject argsObj;
        try
        {
            argsObj = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson) as JsonObject ?? new JsonObject();
        }
        catch
        {
            argsObj = new JsonObject();
        }

        var beforeExpiry = tool.Config.Settings.TryGetValue("token_expires_utc", out var exp) ? exp : string.Empty;
        var res = await tool.Provider.ExecuteActionAsync(tool.Config, tool.Action.Name, argsObj, cancellationToken);
        var afterExpiry = tool.Config.Settings.TryGetValue("token_expires_utc", out var exp2) ? exp2 : string.Empty;

        // Simpan ulang connectors.json bila OAuth access token baru saja di-refresh
        if (!string.Equals(beforeExpiry, afterExpiry, StringComparison.Ordinal))
        {
            try
            {
                var all = LoadCatalogWithState();
                var idx = all.FindIndex(c => c.Kind == tool.Config.Kind);
                if (idx >= 0)
                {
                    all[idx] = tool.Config;
                    SaveAll(all);
                }
            }
            catch { }
        }

        return res;
    }

    public static OAuthProviderEndpoints? GetOAuthEndpoints(ConnectorKind kind) => kind switch
    {
        ConnectorKind.Gmail => GoogleOAuthSupport.CreateEndpoints(GmailConnectorProvider.Scope),
        ConnectorKind.GoogleDrive => GoogleOAuthSupport.CreateEndpoints(GoogleDriveConnectorProvider.Scope),
        ConnectorKind.GoogleDocs => GoogleOAuthSupport.CreateEndpoints(GoogleDocsConnectorProvider.Scope),
        ConnectorKind.GoogleSheets => GoogleOAuthSupport.CreateEndpoints(GoogleSheetsConnectorProvider.Scope),
        ConnectorKind.OneDrive => OneDriveConnectorProvider.CreateEndpoints(),
        _ => null
    };

    private static string SanitizeToolToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "connector";
        var chars = raw.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_')
            .ToArray();
        return new string(chars).Trim('_');
    }
}
