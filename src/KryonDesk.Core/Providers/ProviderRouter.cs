using KryonDesk.Core.Agy;
using KryonDesk.Core.Copilot;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;

namespace KryonDesk.Core.Providers;

// Router terpusat yang memilih adapter provider tepat, mendekripsi API key/PAT akun aktif manual (tanpa auto-rotasi), dan mencatat usage
public sealed class ProviderRouter
{
    private readonly OpenAiCompatibleClient _openAiClient;
    private readonly AnthropicClient _anthropicClient;
    private readonly GeminiClient _geminiClient;
    private readonly CopilotCliBinaryService? _copilotBinary;
    private readonly CopilotQuotaService? _copilotQuota;
    private readonly CopilotAcpClient? _copilotAcp;
    private readonly AgyCliBinaryService? _agyBinary;
    private readonly AgyUsageService? _agyUsage;
    private readonly AgyAcpClient? _agyAcp;
    private readonly WorkspaceStore _store;
    private readonly AppLogService _log;
    private readonly Lock _usageLock = new();

    public ProviderRouter(
        HttpClient httpClient,
        WorkspaceStore store,
        AppLogService log,
        CopilotCliBinaryService? copilotBinary = null,
        CopilotQuotaService? copilotQuota = null,
        CopilotAcpClient? copilotAcp = null,
        AgyCliBinaryService? agyBinary = null,
        AgyUsageService? agyUsage = null,
        AgyAcpClient? agyAcp = null)
    {
        _openAiClient = new OpenAiCompatibleClient(httpClient);
        _anthropicClient = new AnthropicClient(httpClient);
        _geminiClient = new GeminiClient(httpClient);
        _copilotBinary = copilotBinary;
        _copilotQuota = copilotQuota;
        _copilotAcp = copilotAcp;
        _agyBinary = agyBinary;
        _agyUsage = agyUsage;
        _agyAcp = agyAcp;
        _store = store;
        _log = log;
    }

    public IAiProviderClient GetClient(ProviderKind kind) => kind switch
    {
        ProviderKind.Anthropic => _anthropicClient,
        ProviderKind.Gemini => _geminiClient,
        _ => _openAiClient
    };

    public AppSettings LoadSettings() => _store.LoadSettings();

    public AgyAccountProfile? ResolveActiveAgyAccount(string? accountIdOverride = null)
    {
        var accounts = _store.LoadAccounts();
        if (!string.IsNullOrWhiteSpace(accountIdOverride))
        {
            return accounts.AgyAccounts.FirstOrDefault(a =>
                a.Id.Equals(accountIdOverride, StringComparison.OrdinalIgnoreCase));
        }
        return accounts.GetActiveAgyAccount();
    }

    public CopilotAccountProfile? ResolveActiveCopilotAccount(string? accountIdOverride = null)
    {
        var accounts = _store.LoadAccounts();
        if (!string.IsNullOrWhiteSpace(accountIdOverride))
        {
            return accounts.CopilotAccounts.FirstOrDefault(a =>
                a.Id.Equals(accountIdOverride, StringComparison.OrdinalIgnoreCase));
        }
        return accounts.GetActiveCopilotAccount();
    }

    public string ResolveApiKey(ProviderConfig provider, string? accountIdOverride = null)
    {
        if (provider.Kind == ProviderKind.GitHubModels)
        {
            var accounts = _store.LoadAccounts();
            if (accounts.CopilotAccounts.Count > 0)
            {
                var target = !string.IsNullOrWhiteSpace(accountIdOverride)
                    ? accounts.CopilotAccounts.FirstOrDefault(a => a.Id.Equals(accountIdOverride, StringComparison.OrdinalIgnoreCase))
                    : accounts.GetActiveCopilotAccount();
                // Selalu gunakan PAT dari 1 akun Copilot yang dipilih manual (tanpa fallback/rotasi ke akun lain)
                return target is not null && target.HasPat
                    ? DpapiSecretStore.Decrypt(target.EncryptedPat)
                    : string.Empty;
            }
        }

        return DpapiSecretStore.Decrypt(provider.EncryptedApiKey);
    }

    public IAsyncEnumerable<AiStreamEvent> StreamChatAsync(
        ProviderConfig provider,
        AiChatRequest request,
        CancellationToken cancellationToken = default,
        string? accountIdOverride = null)
    {
        var apiKey = ResolveApiKey(provider, accountIdOverride);
        _log.Info("Provider", $"Streaming chat via {provider.Name} ({provider.Kind}) model={request.ModelId}");
        return GetClient(provider.Kind).StreamChatAsync(provider, apiKey, request, cancellationToken);
    }

    public async Task<List<ModelDescriptor>> RefreshModelsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken = default,
        string? accountIdOverride = null)
    {
        List<ModelDescriptor> models;
        if (provider.Kind == ProviderKind.AntigravityCli && _agyAcp is not null)
        {
            var activeAccount = ResolveActiveAgyAccount(accountIdOverride);
            var settings = _store.LoadSettings();
            var (discoveredModels, detectedTier) = await _agyAcp.DiscoverModelsWithTierAsync(provider, activeAccount?.Id, settings, null, cancellationToken);
            models = discoveredModels;
            if (models.Count == 0)
            {
                models = AgyAcpClient.GetDefaultAgyModels(provider);
            }

            if (!string.IsNullOrWhiteSpace(detectedTier) && activeAccount is not null)
            {
                var latestAccounts = _store.LoadAccounts();
                var stored = latestAccounts.AgyAccounts.FirstOrDefault(a => a.Id.Equals(activeAccount.Id, StringComparison.OrdinalIgnoreCase));
                if (stored is not null && !string.Equals(stored.PlanLabel, detectedTier, StringComparison.Ordinal))
                {
                    stored.PlanLabel = detectedTier;
                    _store.SaveAccounts(latestAccounts);
                }
            }
        }
        else if (provider.Kind == ProviderKind.GitHubModels && _copilotAcp is not null)
        {
            var apiKey = ResolveApiKey(provider, accountIdOverride);
            models = await _copilotAcp.DiscoverModelsAsync(provider, apiKey, null, cancellationToken);
            if (models.Count == 0)
            {
                models = CopilotAcpClient.GetDefaultCopilotModels(provider);
            }
        }
        else
        {
            var apiKey = ResolveApiKey(provider, accountIdOverride);
            models = await GetClient(provider.Kind).FetchModelsAsync(provider, apiKey, cancellationToken);
        }

        if (models.Count > 0)
        {
            provider.CachedModels = models;
        }
        _log.Info("Provider", $"Refreshed {models.Count} models from {provider.Name}");
        return models;
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken = default,
        string? accountIdOverride = null)
    {
        if (provider.Kind == ProviderKind.AntigravityCli && _agyBinary is not null)
        {
            var settings = _store.LoadSettings();
            var bin = await _agyBinary.DetectAsync(settings.AgyExecutablePath, cancellationToken);
            if (!bin.IsInstalled)
            {
                return (false, bin.DiagnosticMessage);
            }

            var activeAccount = ResolveActiveAgyAccount(accountIdOverride);
            if (activeAccount is null)
            {
                return (false, $"Antigravity CLI {bin.Version} detected ({bin.SourceLabel}), but no account profile is configured. Add an account in Settings -> Accounts.");
            }

            var auth = await _agyBinary.CheckAuthStatusAsync(activeAccount.Id, settings.AgyExecutablePath, cancellationToken);
            if (!auth.IsAuthenticated)
            {
                return (false, $"Antigravity CLI {bin.Version} ready, but profile '{activeAccount.DisplayTitle}' is not signed in. Click Sign In in Settings -> Accounts.");
            }

            var quota = _agyUsage is not null
                ? await _agyUsage.TryFetchRealtimeQuotaAsync(activeAccount.Id, settings.AgyExecutablePath, cancellationToken)
                : null;
            var agyMsg = quota is not null && quota.HasQuota
                ? $"Antigravity CLI {bin.Version} ready · {auth.AccountLabel} · {quota.PrimarySummary}"
                : $"Antigravity CLI {bin.Version} ready · Signed in ({auth.AccountLabel}).";
            _log.Info("Provider", $"Connection test for {provider.Name}: {agyMsg}");
            return (true, agyMsg);
        }

        var apiKey = ResolveApiKey(provider, accountIdOverride);
        if (provider.Kind == ProviderKind.GitHubModels && _copilotBinary is not null)
        {
            var bin = await _copilotBinary.DetectAsync(cancellationToken);
            if (!bin.IsInstalled)
            {
                return (false, bin.DiagnosticMessage);
            }
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return (false, "GitHub PAT is required for the active Copilot account. Configure a Fine-Grained PAT (github_pat_...) in Settings -> Accounts.");
            }
            var quota = _copilotQuota is not null ? await _copilotQuota.TryFetchRealtimeQuotaAsync(apiKey, cancellationToken) : null;
            var msg = quota is not null && quota.HasQuota
                ? $"Copilot CLI {bin.Version} ready · {quota.PlanLabel} ({quota.CreditsSummary})"
                : $"Copilot CLI {bin.Version} ready (PAT configured).";
            _log.Info("Provider", $"Connection test for {provider.Name}: {msg}");
            return (true, msg);
        }

        var result = await GetClient(provider.Kind).TestConnectionAsync(provider, apiKey, cancellationToken);
        _log.Write(result.Success ? "INFO" : "WARN", "Provider", $"Connection test for {provider.Name}: {result.Message}");
        return result;
    }

    public static double EstimateCost(ModelDescriptor? model, TokenUsage usage)
    {
        if (model is null || usage.TotalTokens == 0)
        {
            return 0;
        }

        var inCost = (usage.InputTokens / 1_000_000.0) * model.InputPricePerMillion;
        var outCost = ((usage.OutputTokens + usage.ReasoningTokens) / 1_000_000.0) * model.OutputPricePerMillion;
        return Math.Round(inCost + outCost, 6);
    }

    public void RecordUsage(
        ProviderConfig provider,
        ModelDescriptor? model,
        string modelId,
        TokenUsage usage,
        string? projectId = null,
        string? projectName = null)
    {
        // Provider berbasis akun/kuota (Antigravity CLI & GitHub Copilot) memiliki panel kuota live tersendiri, tidak dicatat sebagai BYOK token/cost
        if (provider.IsAccountBased || usage.TotalTokens == 0)
        {
            return;
        }

        usage.EstimatedCostUsd = EstimateCost(model, usage);
        var nowUtc = DateTimeOffset.UtcNow;
        var monthKey = ByokBudgetAnalyticsHelper.GetMonthKey(nowUtc);
        var normalizedProjectId = string.IsNullOrWhiteSpace(projectId)
            ? ByokBudgetAnalyticsHelper.UnassignedProjectId
            : projectId.Trim();
        var normalizedProjectName = string.IsNullOrWhiteSpace(projectName)
            ? ByokBudgetAnalyticsHelper.UnassignedProjectName
            : projectName.Trim();

        // Sinkronisasi read-modify-write usage.json agar eksekusi paralel tidak saling menimpa
        lock (_usageLock)
        {
            var summary = _store.LoadUsage();
            var existing = summary.Entries.FirstOrDefault(e =>
                e.ProviderId == provider.Id &&
                e.ModelId.Equals(modelId, StringComparison.OrdinalIgnoreCase));

            if (existing is null)
            {
                existing = new UsageEntry
                {
                    ProviderId = provider.Id,
                    ProviderName = provider.Name,
                    ModelId = modelId
                };
                summary.Entries.Add(existing);
            }

            existing.Requests++;
            existing.InputTokens += usage.InputTokens;
            existing.OutputTokens += usage.OutputTokens;
            existing.ReasoningTokens += usage.ReasoningTokens;
            existing.EstimatedCostUsd += usage.EstimatedCostUsd;
            existing.LastUsedAt = nowUtc;

            var existingProject = summary.ProjectEntries.FirstOrDefault(e =>
                e.ProjectId.Equals(normalizedProjectId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.MonthKey, monthKey, StringComparison.Ordinal));

            if (existingProject is null)
            {
                existingProject = new ProjectUsageEntry
                {
                    ProjectId = normalizedProjectId,
                    ProjectName = normalizedProjectName,
                    MonthKey = monthKey
                };
                summary.ProjectEntries.Add(existingProject);
            }
            else if (!string.IsNullOrWhiteSpace(projectName))
            {
                existingProject.ProjectName = normalizedProjectName;
            }

            existingProject.Requests++;
            existingProject.InputTokens += usage.InputTokens;
            existingProject.OutputTokens += usage.OutputTokens;
            existingProject.ReasoningTokens += usage.ReasoningTokens;
            existingProject.EstimatedCostUsd += usage.EstimatedCostUsd;
            existingProject.LastUsedAt = nowUtc;

            _store.SaveUsage(summary);
        }
    }
}
