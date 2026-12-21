namespace KryonDesk.Core.Models;

// Tugas otomatisasi terjadwal (prompt berulang berbasis interval atau ekspresi sederhana)
public sealed class AutomationTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = string.Empty;
    public string ScheduleExpression { get; set; } = "Every 60 min";
    public string CronExpression { get; set; } = string.Empty;
    public int IntervalMinutes { get; set; } = 60;
    public string? ProjectId { get; set; }
    public string? ProviderId { get; set; }
    public string? ModelId { get; set; }
    public string Prompt { get; set; } = string.Empty;
    public PermissionMode PermissionMode { get; set; } = PermissionMode.RequestReview;
    public bool Enabled { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public string LastStatus { get; set; } = "Never run";
    public List<AutomationRunLog> RunLogs { get; set; } = [];
}

public sealed class AutomationRunLog
{
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset FinishedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool Succeeded { get; set; }
    public string Summary { get; set; } = string.Empty;
}
