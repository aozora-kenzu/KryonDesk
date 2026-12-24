namespace KryonDesk.Core.Models;

// Status biner portable GitHub Copilot CLI di data/bin/copilot.exe atau PATH sistem
public sealed class CopilotBinaryStatus
{
    public bool IsInstalled { get; set; }
    public bool IsPortable { get; set; }
    public string ExecutablePath { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string SourceLabel { get; set; } = string.Empty;
    public string DiagnosticMessage { get; set; } = string.Empty;
}

// Ringkasan kuota realtime GitHub Copilot (persentase credits & inline completions)
public sealed class CopilotQuotaInfo
{
    public string PlanLabel { get; set; } = "GitHub Copilot";
    public string AccountLogin { get; set; } = string.Empty;
    public double? CreditsPercentUsed { get; set; }
    public double? CreditsPercentRemaining { get; set; }
    public string CreditsSummary { get; set; } = "Configure Fine-Grained PAT";
    public string CreditsCountSummary { get; set; } = string.Empty;
    public string ResetLabel { get; set; } = string.Empty;
    public double? InlinePercentUsed { get; set; }
    public string InlineSummary { get; set; } = string.Empty;
    public string SourceLabel { get; set; } = string.Empty;
    public bool IsUnlimited { get; set; }
    public DateTimeOffset? LastUpdated { get; set; }

    public bool HasQuota => CreditsPercentUsed.HasValue || IsUnlimited;
    public double CreditsProgressValue => Math.Clamp(CreditsPercentUsed ?? 0.0, 0.0, 100.0);
    public double CreditsRatio => Math.Clamp((CreditsPercentUsed ?? 0.0) / 100.0, 0.0, 1.0);
    public string CreditsPercentText => IsUnlimited
        ? "∞"
        : CreditsPercentUsed.HasValue ? $"{CreditsPercentUsed.Value:0.#}%" : "-";
}
