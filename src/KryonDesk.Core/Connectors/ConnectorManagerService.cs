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
    private readonly Lock _tokenPersistLock = new();

    internal WorkspaceStore Store => _store;
    internal HttpClient HttpClient => _http;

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

    public static bool IsComingSoon(ConnectorKind kind) => kind == ConnectorKind.OneDrive;

    public List<ExposedConnectorTool> GetExposedTools(IEnumerable<ConnectorConfig> connectors)
    {
        var list = new List<ExposedConnectorTool>();
        foreach (var cfg in connectors)
        {
            if (IsComingSoon(cfg.Kind) || !cfg.IsInstalled || !cfg.Enabled || !cfg.IsConnected)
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
            var trimmedSecret = clientSecret.Trim();
            config.EncryptedSecrets["client_secret"] = Security.DpapiSecretStore.Encrypt(trimmedSecret);
            _store.Redactor.RegisterSecret(trimmedSecret);
        }

        var tokenRes = await OAuthPkceHelper.AuthorizeInteractiveAsync(_http, endpoints, clientId, clientSecret, cancellationToken);
        if (!tokenRes.Success)
        {
            config.LastStatus = tokenRes.ErrorMessage;
            return new ConnectorTestResult(false, string.Empty, tokenRes.ErrorMessage);
        }

        OAuthPkceHelper.SaveTokensToConfig(config, tokenRes);
        // Segera daftarkan token OAuth baru ke SecretRedactor sebelum TestConnectionAsync mencatat log
        _store.Redactor.RegisterSecret(tokenRes.AccessToken);
        _store.Redactor.RegisterSecret(tokenRes.RefreshToken);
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

        // Simpan ulang connectors.json bila OAuth access token baru saja di-refresh secara aman terhadap akses paralel
        if (!string.Equals(beforeExpiry, afterExpiry, StringComparison.Ordinal))
        {
            _store.Redactor.RegisterSecret(OAuthPkceHelper.GetDecryptedSecret(tool.Config, "access_token"));
            _store.Redactor.RegisterSecret(OAuthPkceHelper.GetDecryptedSecret(tool.Config, "refresh_token"));

            try
            {
                lock (_tokenPersistLock)
                {
                    var all = LoadCatalogWithState();
                    var idx = all.FindIndex(c => c.Kind == tool.Config.Kind);
                    if (idx >= 0)
                    {
                        var target = all[idx];
                        if (tool.Config.EncryptedSecrets.TryGetValue("access_token", out var encAccess) && !string.IsNullOrWhiteSpace(encAccess))
                        {
                            target.EncryptedSecrets["access_token"] = encAccess;
                        }
                        if (tool.Config.EncryptedSecrets.TryGetValue("refresh_token", out var encRefresh) && !string.IsNullOrWhiteSpace(encRefresh))
                        {
                            target.EncryptedSecrets["refresh_token"] = encRefresh;
                        }
                        if (!string.IsNullOrWhiteSpace(afterExpiry))
                        {
                            target.Settings["token_expires_utc"] = afterExpiry;
                        }
                        SaveAll(all);
                    }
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

    // Sinkronkan OAuth Client ID & Client Secret (terenkripsi DPAPI) antar 4 connector Google Workspace agar cukup diisi sekali
    public static int SyncSharedGoogleOAuthCredentials(IList<ConnectorConfig> connectors, ConnectorConfig source)
    {
        if (!GoogleOAuthSupport.IsGoogleWorkspaceConnector(source.Kind))
        {
            return 0;
        }

        var clientId = source.Settings.TryGetValue("client_id", out var cid) ? cid?.Trim() ?? string.Empty : string.Empty;
        var hasEncryptedSecret = source.EncryptedSecrets.TryGetValue("client_secret", out var encSecret) && !string.IsNullOrWhiteSpace(encSecret);

        if (string.IsNullOrWhiteSpace(clientId) && !hasEncryptedSecret)
        {
            return 0;
        }

        var updated = 0;
        foreach (var target in connectors)
        {
            if (ReferenceEquals(target, source) || !GoogleOAuthSupport.IsGoogleWorkspaceConnector(target.Kind))
            {
                continue;
            }

            var changed = false;
            if (!string.IsNullOrWhiteSpace(clientId) &&
                (!target.Settings.TryGetValue("client_id", out var existingCid) || !string.Equals(existingCid, clientId, StringComparison.Ordinal)))
            {
                target.Settings["client_id"] = clientId;
                changed = true;
            }

            if (hasEncryptedSecret &&
                (!target.EncryptedSecrets.TryGetValue("client_secret", out var existingSec) || !string.Equals(existingSec, encSecret, StringComparison.Ordinal)))
            {
                target.EncryptedSecrets["client_secret"] = encSecret!;
                changed = true;
            }

            if (changed)
            {
                updated++;
            }
        }

        return updated;
    }

    // Lengkapi connector Google Workspace yang masih kosong dengan kredensial OAuth bersama dari connector Google lainnya
    public static bool ApplySharedGoogleOAuthIfMissing(IList<ConnectorConfig> connectors, ConnectorConfig target)
    {
        if (!GoogleOAuthSupport.IsGoogleWorkspaceConnector(target.Kind))
        {
            return false;
        }

        var needsCid = !target.Settings.TryGetValue("client_id", out var targetCid) || string.IsNullOrWhiteSpace(targetCid);
        var needsSec = !target.EncryptedSecrets.TryGetValue("client_secret", out var targetSec) || string.IsNullOrWhiteSpace(targetSec);
        if (!needsCid && !needsSec)
        {
            return false;
        }

        var donor = connectors.FirstOrDefault(c =>
            !ReferenceEquals(c, target) &&
            GoogleOAuthSupport.IsGoogleWorkspaceConnector(c.Kind) &&
            ((needsCid && c.Settings.TryGetValue("client_id", out var dCid) && !string.IsNullOrWhiteSpace(dCid)) ||
             (needsSec && c.EncryptedSecrets.TryGetValue("client_secret", out var dSec) && !string.IsNullOrWhiteSpace(dSec))));

        if (donor is null)
        {
            return false;
        }

        var applied = false;
        if (needsCid && donor.Settings.TryGetValue("client_id", out var donorCid) && !string.IsNullOrWhiteSpace(donorCid))
        {
            target.Settings["client_id"] = donorCid.Trim();
            applied = true;
        }
        if (needsSec && donor.EncryptedSecrets.TryGetValue("client_secret", out var donorSec) && !string.IsNullOrWhiteSpace(donorSec))
        {
            target.EncryptedSecrets["client_secret"] = donorSec;
            applied = true;
        }

        return applied;
    }

    private static string SanitizeToolToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "connector";
        var chars = raw.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_')
            .ToArray();
        return new string(chars).Trim('_');
    }
}
