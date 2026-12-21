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

    public PortablePaths Paths => _paths;
    public ConversationSearchIndex SearchIndex => _searchIndex;

    public WorkspaceStore(PortablePaths paths, SecretRedactor redactor)
    {
        _paths = paths;
        _redactor = redactor;
        _paths.EnsureDirectories();
        _searchIndex = new ConversationSearchIndex(_paths.SearchIndexFile);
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
        foreach (var p in providers)
        {
            if (p.Kind == ProviderKind.GitHubModels)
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

        RegisterProviderSecrets(providers);
        return providers;
    }

    public void SaveProviders(List<ProviderConfig> providers)
    {
        RegisterProviderSecrets(providers);
        JsonFileStore.SaveAtomic(_paths.ProvidersFile, providers);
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
        => JsonFileStore.LoadOrDefault(_paths.AutomationsFile, () => new List<AutomationTask>());

    public void SaveAutomations(List<AutomationTask> tasks)
        => JsonFileStore.SaveAtomic(_paths.AutomationsFile, tasks);

    public List<McpPluginConfig> LoadPlugins()
        => JsonFileStore.LoadOrDefault(_paths.PluginsFile, () => new List<McpPluginConfig>());

    public void SavePlugins(List<McpPluginConfig> plugins)
        => JsonFileStore.SaveAtomic(_paths.PluginsFile, plugins);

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

    private void RegisterProviderSecrets(IEnumerable<ProviderConfig> providers)
    {
        _redactor.ClearRegistered();
        foreach (var p in providers)
        {
            if (p.HasApiKey)
            {
                var plain = DpapiSecretStore.Decrypt(p.EncryptedApiKey);
                _redactor.RegisterSecret(plain);
            }
        }
    }

    public static List<ProviderConfig> CreateDefaultProviders() =>
    [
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
