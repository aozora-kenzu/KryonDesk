using KryonDesk.Core.Agy;
using KryonDesk.Core.Copilot;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;

namespace KryonDesk.Core.Storage;

// Repository utama seluruh state portable KryonDesk di folder data/
public sealed class WorkspaceStore : IDisposable
{
    private readonly PortablePaths _paths;
    private readonly SecretRedactor _redactor;
    private readonly ConversationSearchIndex _searchIndex;
    private readonly Lock _secretsSyncLock = new();

    public PortablePaths Paths => _paths;
    public ConversationSearchIndex SearchIndex => _searchIndex;
    internal SecretRedactor Redactor => _redactor;

    public WorkspaceStore(PortablePaths paths, SecretRedactor redactor, Action<string, Exception>? onSearchIndexError = null)
    {
        _paths = paths;
        _redactor = redactor;
        _paths.EnsureDirectories();
        _searchIndex = new ConversationSearchIndex(
            _paths.SearchIndexFile,
            onSearchIndexError ?? LogSearchIndexErrorFallback);
    }

    private void LogSearchIndexErrorFallback(string message, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(_paths.LogsDirectory);
            var safeMsg = _redactor.Redact($"{message} | {ex.GetType().Name}: {ex.Message}");
            var line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] [ERROR] [SearchIndex] {safeMsg}{Environment.NewLine}";
            var path = _paths.GetDailyLogFile(DateTimeOffset.Now);
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(fs, new System.Text.UTF8Encoding(false));
            writer.Write(line);
        }
        catch
        {
            // Jangan ganggu alur penyimpanan bila penulisan log error gagal
        }
    }

    public AppSettings LoadSettings()
    {
        var settings = JsonFileStore.LoadOrDefault(_paths.SettingsFile, () => new AppSettings());
        if (!File.Exists(_paths.SettingsFile))
        {
            SaveSettings(settings);
        }
        return settings;
    }

    public void SaveSettings(AppSettings settings) => JsonFileStore.SaveAtomic(_paths.SettingsFile, settings);

    public List<ProviderConfig> LoadProviders()
    {
        var providers = JsonFileStore.LoadOrDefault(_paths.ProvidersFile, CreateDefaultProviders);
        if (providers.Count == 0)
        {
            providers = CreateDefaultProviders();
        }

        if (!File.Exists(_paths.ProvidersFile))
        {
            SaveProviders(providers);
        }

        var recoveredCopilotModels = false;
        if (!providers.Any(p => p.Kind == ProviderKind.AntigravityCli))
        {
            providers.Insert(0, CreateDefaultAntigravityProvider());
            recoveredCopilotModels = true;
        }

        foreach (var p in providers)
        {
            if (p.Kind == ProviderKind.AntigravityCli)
            {
                if (p.CachedModels.Count == 0 || !p.CachedModels.Any(m => AgyAcpClient.IsAutoModel(m.Id)))
                {
                    p.CachedModels = AgyAcpClient.GetDefaultAgyModels(p);
                    p.DefaultModel = AgyAcpClient.AutoModelId;
                    recoveredCopilotModels = true;
                }
                else
                {
                    foreach (var m in p.CachedModels)
                    {
                        var normalized = AgyAcpClient.NormalizeModelDisplayName(m.Id, m.DisplayName);
                        if (!string.Equals(m.DisplayName, normalized, StringComparison.Ordinal))
                        {
                            m.DisplayName = normalized;
                            recoveredCopilotModels = true;
                        }
                    }
                }
            }
            else if (p.Kind == ProviderKind.GitHubModels)
            {
                if (p.Name.Equals("GitHub Models (PAT)", StringComparison.OrdinalIgnoreCase) ||
                    p.Name.Equals("GitHub Copilot (PAT)", StringComparison.OrdinalIgnoreCase))
                {
                    p.Name = "GitHub Copilot";
                    recoveredCopilotModels = true;
                }

                if (p.CachedModels.Count == 0 || !p.CachedModels.Any(m => CopilotAcpClient.IsAutoModel(m.Id)))
                {
                    p.CachedModels = CopilotAcpClient.GetDefaultCopilotModels(p);
                    p.DefaultModel = CopilotAcpClient.AutoModelId;
                    recoveredCopilotModels = true;
                }
                else
                {
                    foreach (var m in p.CachedModels.Where(m => CopilotAcpClient.IsAutoModel(m.Id)))
                    {
                        if (m.DisplayName != CopilotAcpClient.AutoModelDisplayName)
                        {
                            m.DisplayName = CopilotAcpClient.AutoModelDisplayName;
                            recoveredCopilotModels = true;
                        }
                    }
                }
            }

            foreach (var m in p.CachedModels)
            {
                m.ProviderId = p.Id;
                m.ProviderName = p.Name;
                m.ProviderKind = p.Kind;
                ModelEffortDetector.Apply(m);
            }
        }

        if (recoveredCopilotModels)
        {
            SaveProviders(providers);
        }

        RegisterAllSecrets(providers, null);
        return providers;
    }

    public void SaveProviders(List<ProviderConfig> providers)
    {
        lock (_secretsSyncLock)
        {
            JsonFileStore.SaveAtomic(_paths.ProvidersFile, providers);
            RegisterAllSecretsLocked(providers, null, null);
        }
    }

    public CliAccountsStoreData LoadAccounts(List<ProviderConfig>? existingProviders = null)
    {
        var existed = File.Exists(_paths.AccountsFile);
        var accounts = JsonFileStore.LoadOrDefault(_paths.AccountsFile, () => new CliAccountsStoreData());
        var changed = !existed;

        // Migrasi otomatis PAT GitHub Copilot dari providers.json lama menjadi akun Copilot pertama
        if (accounts.CopilotAccounts.Count == 0)
        {
            var providers = existingProviders ?? (File.Exists(_paths.ProvidersFile)
                ? JsonFileStore.LoadOrDefault(_paths.ProvidersFile, () => new List<ProviderConfig>())
                : []);
            var legacyCopilot = providers.FirstOrDefault(p => p.Kind == ProviderKind.GitHubModels && p.HasApiKey);
            if (legacyCopilot is not null)
            {
                accounts.CopilotAccounts.Add(new CopilotAccountProfile
                {
                    Id = "default",
                    Label = "Primary GitHub",
                    PlanLabel = "GitHub Copilot",
                    EncryptedPat = legacyCopilot.EncryptedApiKey,
                    CreatedAt = legacyCopilot.CreatedAt
                });
                accounts.ActiveCopilotAccountId = "default";
                changed = true;
            }
        }

        // Pastikan ActiveAccountId selalu menunjuk akun yang valid bila daftar tidak kosong
        if (accounts.AgyAccounts.Count > 0 &&
            (string.IsNullOrWhiteSpace(accounts.ActiveAgyAccountId) ||
             !accounts.AgyAccounts.Any(a => a.Id.Equals(accounts.ActiveAgyAccountId, StringComparison.OrdinalIgnoreCase))))
        {
            accounts.ActiveAgyAccountId = accounts.AgyAccounts[0].Id;
            changed = true;
        }
        else if (accounts.AgyAccounts.Count == 0 && accounts.ActiveAgyAccountId is not null)
        {
            accounts.ActiveAgyAccountId = null;
            changed = true;
        }

        if (accounts.CopilotAccounts.Count > 0 &&
            (string.IsNullOrWhiteSpace(accounts.ActiveCopilotAccountId) ||
             !accounts.CopilotAccounts.Any(a => a.Id.Equals(accounts.ActiveCopilotAccountId, StringComparison.OrdinalIgnoreCase))))
        {
            accounts.ActiveCopilotAccountId = accounts.CopilotAccounts[0].Id;
            changed = true;
        }
        else if (accounts.CopilotAccounts.Count == 0 && accounts.ActiveCopilotAccountId is not null)
        {
            accounts.ActiveCopilotAccountId = null;
            changed = true;
        }

        if (changed)
        {
            SaveAccounts(accounts);
        }
        else
        {
            RegisterAllSecrets(existingProviders, accounts);
        }

        return accounts;
    }

    public void SaveAccounts(CliAccountsStoreData accounts)
    {
        lock (_secretsSyncLock)
        {
            JsonFileStore.SaveAtomic(_paths.AccountsFile, accounts);
            RegisterAllSecretsLocked(null, accounts, null);
        }
    }

    public List<ProjectItem> LoadProjects()
        => JsonFileStore.LoadOrDefault(_paths.ProjectsFile, () => new List<ProjectItem>());

    public void SaveProjects(List<ProjectItem> projects)
        => JsonFileStore.SaveAtomic(_paths.ProjectsFile, projects);

    public List<SshHostConfig> LoadSshHosts()
        => JsonFileStore.LoadOrDefault(_paths.SshHostsFile, () => new List<SshHostConfig>());

    public void SaveSshHosts(List<SshHostConfig> hosts)
        => JsonFileStore.SaveAtomic(_paths.SshHostsFile, hosts);

    public List<AutomationTask> LoadAutomations()
    {
        var tasks = JsonFileStore.LoadOrDefault(_paths.AutomationsFile, () => new List<AutomationTask>());
        // Daftarkan secret dari disk sebelum dekripsi agar log tetap terredaksi
        RegisterAllSecrets(null, null, null, null, tasks);

        foreach (var task in tasks)
        {
            if (!string.IsNullOrEmpty(task.WebhookUrl))
            {
                task.WebhookUrl = DpapiSecretStore.Decrypt(task.WebhookUrl);
            }
            if (!string.IsNullOrEmpty(task.TelegramBotToken))
            {
                task.TelegramBotToken = DpapiSecretStore.Decrypt(task.TelegramBotToken);
            }
        }
        return tasks;
    }

    public void SaveAutomations(List<AutomationTask> tasks)
    {
        // Enkripsi WebhookUrl & TelegramBotToken pada salinan objek agar instance caller tetap memegang nilai terdekripsi
        var snapshot = tasks.Select(CloneAutomationWithEncryptedSecrets).ToList();
        lock (_secretsSyncLock)
        {
            JsonFileStore.SaveAtomic(_paths.AutomationsFile, snapshot);
            RegisterAllSecretsLocked(null, null, null, null, snapshot);
        }
    }

    private static AutomationTask CloneAutomationWithEncryptedSecrets(AutomationTask source)
    {
        return new AutomationTask
        {
            Id = source.Id,
            Name = source.Name,
            ScheduleExpression = source.ScheduleExpression,
            CronExpression = source.CronExpression,
            IntervalMinutes = source.IntervalMinutes,
            ProjectId = source.ProjectId,
            ProviderId = source.ProviderId,
            ModelId = source.ModelId,
            Prompt = source.Prompt,
            PermissionMode = source.PermissionMode,
            Enabled = source.Enabled,
            LastRunAt = source.LastRunAt,
            LastStatus = source.LastStatus,
            NotificationKind = source.NotificationKind,
            WebhookUrl = string.IsNullOrEmpty(source.WebhookUrl) ? string.Empty : DpapiSecretStore.Encrypt(source.WebhookUrl),
            TelegramBotToken = string.IsNullOrEmpty(source.TelegramBotToken) ? string.Empty : DpapiSecretStore.Encrypt(source.TelegramBotToken),
            TelegramChatId = source.TelegramChatId,
            NotifyOnFailureOnly = source.NotifyOnFailureOnly,
            RunLogs = [.. source.RunLogs]
        };
    }

    public List<McpPluginConfig> LoadPlugins()
    {
        var plugins = JsonFileStore.LoadOrDefault(_paths.PluginsFile, () => new List<McpPluginConfig>());
        // Daftarkan secret dari nilai mentah disk sebelum didekripsi (mendukung nilai terenkripsi DPAPI maupun legacy plaintext)
        RegisterAllSecrets(null, null, null, plugins);

        foreach (var plugin in plugins)
        {
            if (plugin.EnvironmentVariables.Count == 0)
            {
                continue;
            }

            var decrypted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in plugin.EnvironmentVariables)
            {
                decrypted[key] = string.IsNullOrEmpty(value) ? string.Empty : DpapiSecretStore.Decrypt(value);
            }
            plugin.EnvironmentVariables = decrypted;
        }

        return plugins;
    }

    public void SavePlugins(List<McpPluginConfig> plugins)
    {
        // Enkripsi nilai EnvironmentVariables pada salinan objek agar instance caller tetap memegang nilai terdekripsi
        var snapshot = plugins.Select(ClonePluginWithEncryptedEnv).ToList();
        lock (_secretsSyncLock)
        {
            JsonFileStore.SaveAtomic(_paths.PluginsFile, snapshot);
            RegisterAllSecretsLocked(null, null, null, snapshot);
        }
    }

    private static McpPluginConfig ClonePluginWithEncryptedEnv(McpPluginConfig source)
    {
        var encryptedEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source.EnvironmentVariables)
        {
            encryptedEnv[key] = string.IsNullOrEmpty(value) ? string.Empty : DpapiSecretStore.Encrypt(value);
        }

        return new McpPluginConfig
        {
            Id = source.Id,
            Name = source.Name,
            Description = source.Description,
            Transport = source.Transport,
            Command = source.Command,
            Arguments = source.Arguments,
            EndpointUrl = source.EndpointUrl,
            EnvironmentVariables = encryptedEnv,
            Enabled = source.Enabled,
            DiscoveredTools = source.DiscoveredTools,
            LastStatus = source.LastStatus,
            ReadGroupDefault = source.ReadGroupDefault,
            WriteDeleteGroupDefault = source.WriteDeleteGroupDefault,
            ActionOverrides = new Dictionary<string, ConnectorActionPermission>(source.ActionOverrides, StringComparer.OrdinalIgnoreCase)
        };
    }

    public List<ConnectorConfig> LoadConnectors()
    {
        var connectors = JsonFileStore.LoadOrDefault(_paths.ConnectorsFile, () => new List<ConnectorConfig>());
        RegisterAllSecrets(null, null, connectors);
        return connectors;
    }

    public void SaveConnectors(List<ConnectorConfig> connectors)
    {
        lock (_secretsSyncLock)
        {
            JsonFileStore.SaveAtomic(_paths.ConnectorsFile, connectors);
            RegisterAllSecretsLocked(null, null, connectors);
        }
    }

    public UsageSummary LoadUsage()
        => JsonFileStore.LoadOrDefault(_paths.UsageFile, () => new UsageSummary());

    public void SaveUsage(UsageSummary usage)
        => JsonFileStore.SaveAtomic(_paths.UsageFile, usage);

    public List<ConversationRecord> LoadConversations()
    {
        _paths.EnsureDirectories();
        var list = new List<ConversationRecord>();
        foreach (var file in Directory.EnumerateFiles(_paths.ConversationsDirectory, "*.json"))
        {
            var conv = JsonFileStore.LoadOrDefault<ConversationRecord?>(file, () => null);
            if (conv is not null)
            {
                list.Add(conv);
            }
        }
        var ordered = list.OrderByDescending(c => c.UpdatedAt).ToList();
        _searchIndex.SyncAll(ordered);
        return ordered;
    }

    public void SaveConversation(ConversationRecord conversation, bool touchTimestamp = true)
    {
        if (touchTimestamp)
        {
            conversation.UpdatedAt = DateTimeOffset.UtcNow;
        }
        JsonFileStore.SaveAtomic(_paths.GetConversationFile(conversation.Id), conversation);
        _searchIndex.Upsert(conversation);
    }

    public void DeleteConversation(string conversationId)
    {
        var path = _paths.GetConversationFile(conversationId);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
        _searchIndex.Delete(conversationId);
    }

    public List<string> SearchConversationIds(string query, int limit = 25)
        => _searchIndex.SearchIds(query, limit);

    public void Dispose()
    {
        _searchIndex.Dispose();
    }

    private void RegisterAllSecrets(
        IEnumerable<ProviderConfig>? providers,
        CliAccountsStoreData? accounts,
        IEnumerable<ConnectorConfig>? connectors = null,
        IEnumerable<McpPluginConfig>? plugins = null,
        IEnumerable<AutomationTask>? automations = null)
    {
        lock (_secretsSyncLock)
        {
            RegisterAllSecretsLocked(providers, accounts, connectors, plugins, automations);
        }
    }

    private void RegisterAllSecretsLocked(
        IEnumerable<ProviderConfig>? providers,
        CliAccountsStoreData? accounts,
        IEnumerable<ConnectorConfig>? connectors,
        IEnumerable<McpPluginConfig>? plugins = null,
        IEnumerable<AutomationTask>? automations = null)
    {
        var effectiveProviders = providers ?? (File.Exists(_paths.ProvidersFile)
            ? JsonFileStore.LoadOrDefault(_paths.ProvidersFile, () => new List<ProviderConfig>())
            : []);
        var effectiveAccounts = accounts ?? (File.Exists(_paths.AccountsFile)
            ? JsonFileStore.LoadOrDefault(_paths.AccountsFile, () => new CliAccountsStoreData())
            : new CliAccountsStoreData());
        var effectiveConnectors = connectors ?? (File.Exists(_paths.ConnectorsFile)
            ? JsonFileStore.LoadOrDefault(_paths.ConnectorsFile, () => new List<ConnectorConfig>())
            : []);
        var effectivePlugins = plugins ?? (File.Exists(_paths.PluginsFile)
            ? JsonFileStore.LoadOrDefault(_paths.PluginsFile, () => new List<McpPluginConfig>())
            : []);
        var effectiveAutomations = automations ?? (File.Exists(_paths.AutomationsFile)
            ? JsonFileStore.LoadOrDefault(_paths.AutomationsFile, () => new List<AutomationTask>())
            : []);

        var collected = new List<string>();
        foreach (var p in effectiveProviders)
        {
            if (p.HasApiKey)
            {
                var plain = DpapiSecretStore.Decrypt(p.EncryptedApiKey);
                if (!string.IsNullOrWhiteSpace(plain))
                {
                    collected.Add(plain);
                }
            }
        }
        foreach (var acc in effectiveAccounts.CopilotAccounts)
        {
            if (acc.HasPat)
            {
                var plain = DpapiSecretStore.Decrypt(acc.EncryptedPat);
                if (!string.IsNullOrWhiteSpace(plain))
                {
                    collected.Add(plain);
                }
            }
        }
        foreach (var conn in effectiveConnectors)
        {
            foreach (var encrypted in conn.EncryptedSecrets.Values)
            {
                if (!string.IsNullOrWhiteSpace(encrypted))
                {
                    var plain = DpapiSecretStore.Decrypt(encrypted);
                    if (!string.IsNullOrWhiteSpace(plain))
                    {
                        collected.Add(plain);
                    }
                }
            }
        }
        foreach (var plugin in effectivePlugins)
        {
            foreach (var envVal in plugin.EnvironmentVariables.Values)
            {
                if (!string.IsNullOrWhiteSpace(envVal))
                {
                    var plain = DpapiSecretStore.Decrypt(envVal);
                    if (!string.IsNullOrWhiteSpace(plain))
                    {
                        collected.Add(plain);
                    }
                }
            }
        }
        foreach (var auto in effectiveAutomations)
        {
            if (!string.IsNullOrWhiteSpace(auto.WebhookUrl))
            {
                var plain = DpapiSecretStore.Decrypt(auto.WebhookUrl);
                if (!string.IsNullOrWhiteSpace(plain))
                {
                    collected.Add(plain);
                }
            }
            if (!string.IsNullOrWhiteSpace(auto.TelegramBotToken))
            {
                var plain = DpapiSecretStore.Decrypt(auto.TelegramBotToken);
                if (!string.IsNullOrWhiteSpace(plain))
                {
                    collected.Add(plain);
                }
            }
        }

        // Ganti seluruh secret secara atomik agar tidak ada jeda log tanpa redaksi
        _redactor.ReplaceRegistered(collected);
    }

    public static ProviderConfig CreateDefaultAntigravityProvider() => new()
    {
        Id = "antigravity-cli",
        Name = "Antigravity CLI",
        Kind = ProviderKind.AntigravityCli,
        BaseUrl = "Antigravity CLI (agy acp)",
        DefaultModel = AgyAcpClient.AutoModelId,
        Enabled = true,
        CachedModels =
        [
            new()
            {
                Id = AgyAcpClient.AutoModelId,
                DisplayName = AgyAcpClient.AutoModelDisplayName,
                ProviderId = "antigravity-cli",
                ProviderName = "Antigravity CLI",
                ProviderKind = ProviderKind.AntigravityCli,
                ContextWindow = 1_000_000,
                SupportsTools = true,
                Badge = "Auto"
            }
        ]
    };

    public static List<ProviderConfig> CreateDefaultProviders() =>
    [
        CreateDefaultAntigravityProvider(),
        new()
        {
            Id = "openai",
            Name = "OpenAI",
            Kind = ProviderKind.OpenAI,
            BaseUrl = "https://api.openai.com/v1",
            DefaultModel = "gpt-4.1",
            Enabled = true,
            CachedModels =
            [
                new() { Id = "gpt-4.1", DisplayName = "GPT-4.1", ProviderId = "openai", ProviderName = "OpenAI", ProviderKind = ProviderKind.OpenAI, ContextWindow = 1_047_576, SupportsTools = true, InputPricePerMillion = 2.0, OutputPricePerMillion = 8.0 },
                new() { Id = "gpt-4.1-mini", DisplayName = "GPT-4.1 Mini", ProviderId = "openai", ProviderName = "OpenAI", ProviderKind = ProviderKind.OpenAI, ContextWindow = 1_047_576, SupportsTools = true, InputPricePerMillion = 0.4, OutputPricePerMillion = 1.6 },
                new() { Id = "o4-mini", DisplayName = "o4-mini", ProviderId = "openai", ProviderName = "OpenAI", ProviderKind = ProviderKind.OpenAI, ContextWindow = 200_000, SupportsTools = true, SupportsReasoning = true, InputPricePerMillion = 1.1, OutputPricePerMillion = 4.4, Badge = "Reasoning" }
            ]
        },
        new()
        {
            Id = "openrouter",
            Name = "OpenRouter",
            Kind = ProviderKind.OpenRouter,
            BaseUrl = "https://openrouter.ai/api/v1",
            DefaultModel = "anthropic/claude-sonnet-4",
            Enabled = true,
            CachedModels =
            [
                new() { Id = "anthropic/claude-sonnet-4", DisplayName = "Claude Sonnet 4", ProviderId = "openrouter", ProviderName = "OpenRouter", ProviderKind = ProviderKind.OpenRouter, ContextWindow = 200_000, SupportsTools = true, SupportsReasoning = true, InputPricePerMillion = 3.0, OutputPricePerMillion = 15.0 },
                new() { Id = "google/gemini-2.5-pro", DisplayName = "Gemini 2.5 Pro", ProviderId = "openrouter", ProviderName = "OpenRouter", ProviderKind = ProviderKind.OpenRouter, ContextWindow = 1_000_000, SupportsTools = true, SupportsReasoning = true, InputPricePerMillion = 1.25, OutputPricePerMillion = 10.0 },
                new() { Id = "deepseek/deepseek-r1", DisplayName = "DeepSeek R1", ProviderId = "openrouter", ProviderName = "OpenRouter", ProviderKind = ProviderKind.OpenRouter, ContextWindow = 128_000, SupportsTools = false, SupportsReasoning = true, InputPricePerMillion = 0.55, OutputPricePerMillion = 2.19, Badge = "Reasoning" }
            ]
        },
        new()
        {
            Id = "anthropic",
            Name = "Anthropic",
            Kind = ProviderKind.Anthropic,
            BaseUrl = "https://api.anthropic.com",
            DefaultModel = "claude-sonnet-4-20250514",
            Enabled = true,
            CachedModels =
            [
                new() { Id = "claude-sonnet-4-20250514", DisplayName = "Claude Sonnet 4", ProviderId = "anthropic", ProviderName = "Anthropic", ProviderKind = ProviderKind.Anthropic, ContextWindow = 200_000, SupportsTools = true, SupportsReasoning = true, InputPricePerMillion = 3.0, OutputPricePerMillion = 15.0 },
                new() { Id = "claude-opus-4-20250514", DisplayName = "Claude Opus 4", ProviderId = "anthropic", ProviderName = "Anthropic", ProviderKind = ProviderKind.Anthropic, ContextWindow = 200_000, SupportsTools = true, SupportsReasoning = true, InputPricePerMillion = 15.0, OutputPricePerMillion = 75.0, Badge = "Flagship" },
                new() { Id = "claude-3-5-haiku-20241022", DisplayName = "Claude 3.5 Haiku", ProviderId = "anthropic", ProviderName = "Anthropic", ProviderKind = ProviderKind.Anthropic, ContextWindow = 200_000, SupportsTools = true, InputPricePerMillion = 0.8, OutputPricePerMillion = 4.0 }
            ]
        },
        new()
        {
            Id = "gemini",
            Name = "Gemini",
            Kind = ProviderKind.Gemini,
            BaseUrl = "https://generativelanguage.googleapis.com",
            DefaultModel = "gemini-2.5-pro",
            Enabled = true,
            CachedModels =
            [
                new() { Id = "gemini-2.5-pro", DisplayName = "Gemini 2.5 Pro", ProviderId = "gemini", ProviderName = "Gemini", ProviderKind = ProviderKind.Gemini, ContextWindow = 1_048_576, SupportsTools = true, SupportsReasoning = true, InputPricePerMillion = 1.25, OutputPricePerMillion = 10.0, Badge = "Pro" },
                new() { Id = "gemini-2.5-flash", DisplayName = "Gemini 2.5 Flash", ProviderId = "gemini", ProviderName = "Gemini", ProviderKind = ProviderKind.Gemini, ContextWindow = 1_048_576, SupportsTools = true, SupportsReasoning = true, InputPricePerMillion = 0.15, OutputPricePerMillion = 0.60, Badge = "Fast" }
            ]
        },
        new()
        {
            Id = "github-models",
            Name = "GitHub Copilot",
            Kind = ProviderKind.GitHubModels,
            BaseUrl = "Portable Copilot CLI (ACP)",
            DefaultModel = CopilotAcpClient.AutoModelId,
            Enabled = true,
            CachedModels =
            [
                new() { Id = CopilotAcpClient.AutoModelId, DisplayName = CopilotAcpClient.AutoModelDisplayName, ProviderId = "github-models", ProviderName = "GitHub Copilot", ProviderKind = ProviderKind.GitHubModels, ContextWindow = 200_000, SupportsTools = true, Badge = "Auto" }
            ]
        },
        new()
        {
            Id = "custom-api",
            Name = "Custom OpenAI-Compatible",
            Kind = ProviderKind.CustomOpenAi,
            BaseUrl = "http://localhost:11434/v1",
            DefaultModel = "llama3.2",
            Enabled = false,
            CachedModels =
            [
                new() { Id = "llama3.2", DisplayName = "llama3.2 (Custom)", ProviderId = "custom-api", ProviderName = "Custom OpenAI-Compatible", ProviderKind = ProviderKind.CustomOpenAi, ContextWindow = 128_000, SupportsTools = true, Badge = "Local" }
            ]
        }
    ];
}
