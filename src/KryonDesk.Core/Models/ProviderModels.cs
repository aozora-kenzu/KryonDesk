using System.Text.Json.Serialization;

namespace KryonDesk.Core.Models;

// Jenis provider AI yang didukung KryonDesk
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProviderKind
{
    OpenAI,
    OpenRouter,
    Anthropic,
    Gemini,
    GitHubModels,
    AntigravityCli,
    CustomOpenAi
}

// Konfigurasi satu provider AI beserta API key terenkripsi DPAPI
public sealed class ProviderConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = string.Empty;
    public ProviderKind Kind { get; set; } = ProviderKind.OpenAI;
    public string BaseUrl { get; set; } = string.Empty;
    public string EncryptedApiKey { get; set; } = string.Empty;
    public string OrganizationId { get; set; } = string.Empty;
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, string> CustomHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string DefaultModel { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public List<ModelDescriptor> CachedModels { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public bool HasApiKey => !string.IsNullOrWhiteSpace(EncryptedApiKey);

    [JsonIgnore]
    public bool IsAccountBased => Kind is ProviderKind.AntigravityCli or ProviderKind.GitHubModels;
}

// Tingkat kedalaman reasoning/thinking yang dapat dipilih per model
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ThinkingEffort
{
    Standard,
    Low,
    Medium,
    High,
    ExtraHigh,
    Max
}

// Metadata satu model AI dari provider tertentu
public sealed class ModelDescriptor
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public string ProviderName { get; set; } = string.Empty;
    public ProviderKind ProviderKind { get; set; }
    public int ContextWindow { get; set; } = 128_000;
    public bool SupportsTools { get; set; } = true;
    public bool SupportsReasoning { get; set; }
    public double InputPricePerMillion { get; set; }
    public double OutputPricePerMillion { get; set; }
    public string Badge { get; set; } = string.Empty;
    public List<ThinkingEffort> SupportedEfforts { get; set; } = [];
    public List<string> SupportedParameters { get; set; } = [];
    public string EffortDetectionNote { get; set; } = string.Empty;
}

// Ringkasan pemakaian token dan estimasi biaya untuk satu request/pesan
public sealed class TokenUsage
{
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public int ReasoningTokens { get; set; }
    public double EstimatedCostUsd { get; set; }

    [JsonIgnore]
    public int TotalTokens => InputTokens + OutputTokens + ReasoningTokens;
}

// Ringkasan akumulasi pemakaian token per provider/model
public sealed class UsageEntry
{
    public string ProviderId { get; set; } = string.Empty;
    public string ProviderName { get; set; } = string.Empty;
    public string ModelId { get; set; } = string.Empty;
    public int Requests { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public double EstimatedCostUsd { get; set; }
    public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public long TotalTokens => InputTokens + OutputTokens + ReasoningTokens;
}

// Ringkasan akumulasi pemakaian token per project dan bulan (format yyyy-MM)
public sealed class ProjectUsageEntry
{
    public string ProjectId { get; set; } = string.Empty;
    public string ProjectName { get; set; } = string.Empty;
    public string MonthKey { get; set; } = string.Empty;
    public int Requests { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public double EstimatedCostUsd { get; set; }
    public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public long TotalTokens => InputTokens + OutputTokens + ReasoningTokens;
}

public sealed class UsageSummary
{
    public List<UsageEntry> Entries { get; set; } = [];
    public List<ProjectUsageEntry> ProjectEntries { get; set; } = [];
    public long TotalRequests => Entries.Sum(e => (long)e.Requests);
    public long TotalTokens => Entries.Sum(e => e.TotalTokens);
    public double TotalEstimatedCostUsd => Entries.Sum(e => e.EstimatedCostUsd);
}
