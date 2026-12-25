using KryonDesk.Core.Models;

namespace KryonDesk.Core.Providers;

// Definisi tool standar JSON Schema yang dikirim ke seluruh provider AI
public sealed class AiToolSpec
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string InputSchemaJson { get; set; } = "{\"type\":\"object\",\"properties\":{}}";
}

// Satu pemanggilan tool dari model AI
public sealed class AiToolCall
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ArgumentsJson { get; set; } = "{}";
}

// Hasil eksekusi tool yang dikembalikan ke model AI
public sealed class AiToolResult
{
    public string ToolCallId { get; set; } = string.Empty;
    public string ToolName { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public bool IsError { get; set; }
}

// Konten gambar multimodal (base64) yang dikirim ke provider vision/ACP
public sealed class AiImageContent
{
    public string MimeType { get; set; } = "image/png";
    public string Base64Data { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}

// Satu pesan dalam format internal terpadu lintas provider
public sealed class AiMessage
{
    public string Role { get; set; } = "user"; // system | user | assistant | tool
    public string Content { get; set; } = string.Empty;
    public string? ThinkingContent { get; set; }
    public string? ThinkingSignature { get; set; }
    public List<AiImageContent> Images { get; set; } = [];
    public List<AiToolCall> ToolCalls { get; set; } = [];
    public AiToolResult? ToolResult { get; set; }
}

// Permintaan chat streaming ke provider
public sealed class AiChatRequest
{
    public string ModelId { get; set; } = string.Empty;
    public string SystemPrompt { get; set; } = string.Empty;
    public List<AiMessage> Messages { get; set; } = [];
    public List<AiToolSpec> Tools { get; set; } = [];
    public int MaxTokens { get; set; } = 8192;
    public double Temperature { get; set; } = 0.2;
    public ThinkingEffort ThinkingEffort { get; set; } = ThinkingEffort.Standard;
}

public enum AiStreamEventKind
{
    TextDelta,
    ReasoningDelta,
    ReasoningSignature,
    ToolCallCompleted,
    Usage,
    Error,
    Completed
}

public sealed class AiStreamEvent
{
    public AiStreamEventKind Kind { get; set; }
    public string Text { get; set; } = string.Empty;
    public string? Signature { get; set; }
    public AiToolCall? ToolCall { get; set; }
    public TokenUsage? Usage { get; set; }
}
