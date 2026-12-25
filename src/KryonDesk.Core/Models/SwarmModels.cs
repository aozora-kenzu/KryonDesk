using System.Text.Json.Serialization;

namespace KryonDesk.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SwarmWorkerStatus
{
    Queued,
    CreatingWorktree,
    Running,
    Completed,
    Failed,
    Cancelled
}

// Spesifikasi satu tugas worker dalam eksekusi Multi-Agent Swarm paralel
public sealed class SwarmTaskSpec
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string RoleName { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
}

// Hasil eksekusi satu worker beserta info worktree, langkah, dan diff perubahan
public sealed class SwarmWorkerResult
{
    public string TaskId { get; set; } = string.Empty;
    public string RoleName { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public string WorktreePath { get; set; } = string.Empty;
    public string BranchName { get; set; } = string.Empty;
    public bool UsedIsolatedWorktree { get; set; }
    public SwarmWorkerStatus Status { get; set; } = SwarmWorkerStatus.Queued;
    public string ResponseText { get; set; } = string.Empty;
    public string ErrorMessage { get; set; } = string.Empty;
    public double DurationSeconds { get; set; }
    public List<FileDiffRecord> FileDiffs { get; set; } = [];
    public List<AgentStepItem> Steps { get; set; } = [];
    public TokenUsage? Usage { get; set; }
}

// Progres live satu worker untuk diperbarui di UI kartu Swarm
public sealed record SwarmWorkerProgress(
    string TaskId,
    SwarmWorkerStatus Status,
    string ActivityText,
    string? WorktreePath = null,
    string? BranchName = null,
    int StepCount = 0,
    int DiffCount = 0);

// Permintaan eksekusi Multi-Agent Swarm paralel
public sealed class SwarmRunRequest
{
    public string WorkspaceRoot { get; set; } = string.Empty;
    public string DataDirectory { get; set; } = string.Empty;
    public string? ProjectId { get; set; }
    public string? ProjectName { get; set; }
    public required ProviderConfig Provider { get; set; }
    public required string ModelId { get; set; }
    public ModelDescriptor? ModelDescriptor { get; set; }
    public ThinkingEffort ThinkingEffort { get; set; } = ThinkingEffort.Medium;
    public PermissionMode PermissionMode { get; set; } = PermissionMode.Auto;
    public bool UseIsolatedWorktrees { get; set; } = true;
    public int MaxStepsPerWorker { get; set; } = 12;
    public List<McpPluginConfig> EnabledPlugins { get; set; } = [];
    public List<ConnectorConfig> EnabledConnectors { get; set; } = [];
    public string SystemPromptOverride { get; set; } = string.Empty;
    public string ProjectContextPrompt { get; set; } = string.Empty;
    public required List<SwarmTaskSpec> Tasks { get; set; }
    public Action<SwarmWorkerProgress>? OnWorkerProgress { get; set; }
}
