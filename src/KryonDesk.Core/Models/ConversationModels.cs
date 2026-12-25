using System.Text.Json.Serialization;

namespace KryonDesk.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HostMode
{
    Local,
    Ssh
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WorkspaceMode
{
    Agent,
    ChatOnly
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PermissionMode
{
    RequestReview,
    Auto,
    Turbo
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentStepKind
{
    Think,
    Read,
    Edit,
    Search,
    Command,
    Git,
    Mcp
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentStepStatus
{
    Running,
    Completed,
    Failed,
    Denied
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MessageFeedback
{
    None,
    Up,
    Down
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AttachmentKind
{
    File,
    Folder,
    Snippet,
    Diff,
    Image
}

// Konfigurasi koneksi SSH host untuk eksekusi remote
public sealed class SshHostConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
    public string Username { get; set; } = string.Empty;
    public string IdentityFile { get; set; } = string.Empty;
    public string DefaultRemotePath { get; set; } = "~";
}

// Referensi folder project di sidebar kiri
public sealed class ProjectItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = string.Empty;
    public string LocalPath { get; set; } = string.Empty;
    public HostMode HostMode { get; set; } = HostMode.Local;
    public string? SshHostId { get; set; }
    public bool IsPinned { get; set; }
    public DateTimeOffset LastOpenedAt { get; set; } = DateTimeOffset.UtcNow;
}

// Konteks tambahan yang dilampirkan user ke prompt
public sealed class ContextAttachment
{
    public AttachmentKind Kind { get; set; } = AttachmentKind.File;
    public string Label { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string ContentPreview { get; set; } = string.Empty;
    public string MimeType { get; set; } = string.Empty;
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public long FileSizeBytes { get; set; }

    [JsonIgnore]
    public bool IsImage => Kind == AttachmentKind.Image;
}

// Satu langkah eksekusi agent yang ditampilkan pada timeline collapsible
public sealed class AgentStepItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public AgentStepKind Kind { get; set; } = AgentStepKind.Read;
    public string Summary { get; set; } = string.Empty;
    public string TargetPath { get; set; } = string.Empty;
    public string LineRange { get; set; } = string.Empty;
    public int AddedLines { get; set; }
    public int RemovedLines { get; set; }
    public string Details { get; set; } = string.Empty;
    public AgentStepStatus Status { get; set; } = AgentStepStatus.Running;
    public long DurationMs { get; set; }
}

// Catatan perubahan file (sebelum/sesudah + unified diff)
public sealed class FileDiffRecord
{
    public string RelativePath { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string BeforeContent { get; set; } = string.Empty;
    public string AfterContent { get; set; } = string.Empty;
    public string UnifiedDiff { get; set; } = string.Empty;
    public int AddedLines { get; set; }
    public int RemovedLines { get; set; }
    public bool IsNewFile { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AssistantSegmentKind
{
    Text,
    Activity,
    Plan
}

// Segmen kronologis dalam satu balasan AI (narasi teks, blok langkah kerja/tool, atau kartu checklist plan) agar tampil berurutan rapi
public sealed class AssistantSegment
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public AssistantSegmentKind Kind { get; set; } = AssistantSegmentKind.Text;
    public string Text { get; set; } = string.Empty;
    public string Reasoning { get; set; } = string.Empty;
    public List<AgentStepItem> Steps { get; set; } = [];
    public List<PlanStepItem> PlanSteps { get; set; } = [];
    public double DurationSeconds { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PlanStepStatus
{
    Pending,
    InProgress,
    Done,
    Skipped,
    Failed
}

// Satu item checklist rencana/tugas yang ditampilkan secara live di giliran Assistant
public sealed class PlanStepItem
{
    public string Title { get; set; } = string.Empty;
    public PlanStepStatus Status { get; set; } = PlanStepStatus.Pending;
}

// Satu pesan dalam percakapan
public sealed class ChatMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Role { get; set; } = "user";
    public string Content { get; set; } = string.Empty;
    public string ReasoningContent { get; set; } = string.Empty;
    public List<AgentStepItem> Steps { get; set; } = [];
    public List<PlanStepItem> PlanSteps { get; set; } = [];
    public List<AssistantSegment> Segments { get; set; } = [];
    public List<FileDiffRecord> FileDiffs { get; set; } = [];
    public List<ContextAttachment> Attachments { get; set; } = [];
    public string ModelDisplay { get; set; } = string.Empty;
    public string ProviderName { get; set; } = string.Empty;
    public TokenUsage? Usage { get; set; }
    public double DurationSeconds { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public MessageFeedback Feedback { get; set; } = MessageFeedback.None;
    public bool IsError { get; set; }
}

// Dokumen percakapan lengkap yang disimpan ke data/conversations/{id}.json
public sealed class ConversationRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string? ProjectId { get; set; }
    public string Title { get; set; } = "New Conversation";
    public bool HasCustomTitle { get; set; }
    public HostMode HostMode { get; set; } = HostMode.Local;
    public string? SshHostId { get; set; }
    public string GitBranch { get; set; } = string.Empty;
    public string? WorktreePath { get; set; }
    public string? ProviderId { get; set; }
    public string? ModelId { get; set; }
    public ThinkingEffort ThinkingEffort { get; set; } = ThinkingEffort.Medium;
    public WorkspaceMode WorkspaceMode { get; set; } = WorkspaceMode.Agent;
    public PermissionMode PermissionMode { get; set; } = PermissionMode.RequestReview;
    public bool IsPinned { get; set; }
    public List<ChatMessage> Messages { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
