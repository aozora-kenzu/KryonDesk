namespace KryonDesk.Core.Models;

// Status biner Antigravity CLI (agy.exe) di data/bin/agy.exe, %LOCALAPPDATA%\agy\bin, PATH sistem, atau custom path
public sealed class AgyBinaryStatus
{
    public bool IsInstalled { get; set; }
    public bool IsPortable { get; set; }
    public string ExecutablePath { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string SourceLabel { get; set; } = string.Empty;
    public string DiagnosticMessage { get; set; } = string.Empty;
}

// Status autentikasi akun Google pada profil terisolasi Antigravity CLI
public sealed class AgyAuthStatus
{
    public bool IsAuthenticated { get; set; }
    public bool CheckFailed { get; set; }
    public string AccountLabel { get; set; } = string.Empty;
    public string RawOutput { get; set; } = string.Empty;
    public DateTimeOffset CheckedAt { get; set; } = DateTimeOffset.UtcNow;
}

// Satu baris bucket kuota (mis. Weekly limit / 5h limit) dalam grup model Antigravity CLI
public sealed class AgyQuotaBucket
{
    public string GroupName { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string WindowLabel { get; set; } = string.Empty;
    public double? PercentRemaining { get; set; }
    public double? PercentUsed { get; set; }
    public string ResetLabel { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;

    public bool HasResetLabel => !string.IsNullOrWhiteSpace(ResetLabel);
    public double EffectiveRemainingPercent => Math.Clamp(PercentRemaining ?? (PercentUsed.HasValue ? 100.0 - PercentUsed.Value : 0.0), 0.0, 100.0);
    public double UsedProgressValue => Math.Clamp(PercentUsed ?? (100.0 - EffectiveRemainingPercent), 0.0, 100.0);
    public double RemainingRatio => Math.Clamp(EffectiveRemainingPercent / 100.0, 0.0, 1.0);
    public string RemainingText => PercentRemaining.HasValue
        ? $"{Math.Round(PercentRemaining.Value):0}% left"
        : (PercentUsed.HasValue ? $"{Math.Round(100.0 - PercentUsed.Value):0}% left" : Summary);

    public string RemainingTextColorHex => EffectiveRemainingPercent < 25.0 ? "#fbbf24" : "#9a9aa6";
    public string RingColorHex => EffectiveRemainingPercent switch
    {
        >= 50.0 => "#34d399",
        >= 10.0 => "#fbbf24",
        _ => "#f87171"
    };
}

// Grup kuota model (mis. "Gemini Models" dan "Claude and GPT models") sesuai tampilan Antigravity App
public sealed class AgyQuotaGroup
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<AgyQuotaBucket> Buckets { get; set; } = [];
}

// Ringkasan kuota realtime Antigravity CLI (`agy usage --json`)
public sealed class AgyQuotaInfo
{
    public string PlanLabel { get; set; } = "Antigravity CLI";
    public string AccountEmail { get; set; } = string.Empty;
    public double? PrimaryPercentUsed { get; set; }
    public double? PrimaryPercentRemaining { get; set; }
    public string PrimarySummary { get; set; } = "Sign in to Antigravity CLI to view live quota";
    public string PrimaryDetail { get; set; } = string.Empty;
    public string ResetLabel { get; set; } = string.Empty;
    public string SourceLabel { get; set; } = string.Empty;
    public bool IsUnlimited { get; set; }
    public List<AgyQuotaGroup> Groups { get; set; } = [];
    public List<AgyQuotaBucket> Buckets { get; set; } = [];
    public DateTimeOffset? LastUpdated { get; set; }

    public bool HasQuota => PrimaryPercentUsed.HasValue || PrimaryPercentRemaining.HasValue || IsUnlimited || Buckets.Count > 0 || Groups.Count > 0;
    public double ProgressValue => Math.Clamp(PrimaryPercentUsed ?? (PrimaryPercentRemaining.HasValue ? 100.0 - PrimaryPercentRemaining.Value : 0.0), 0.0, 100.0);
    public double QuotaRatio => Math.Clamp(ProgressValue / 100.0, 0.0, 1.0);
    public string PrimaryPercentText => IsUnlimited
        ? "∞"
        : PrimaryPercentRemaining.HasValue
            ? $"{Math.Round(PrimaryPercentRemaining.Value):0}% left"
            : PrimaryPercentUsed.HasValue
                ? $"{Math.Round(PrimaryPercentUsed.Value):0}% used"
                : "-";
}
