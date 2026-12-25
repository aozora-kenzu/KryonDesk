using System.Globalization;
using System.Text.Json.Serialization;

namespace KryonDesk.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AutomationNotificationKind
{
    None,
    Telegram,
    Discord,
    CustomWebhook
}

// Tugas otomatisasi terjadwal (prompt berulang berbasis interval atau ekspresi Cron) beserta notifikasi eksternal & riwayat eksekusi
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

    // Konfigurasi notifikasi eksternal (WebhookUrl & TelegramBotToken dienkripsi DPAPI di disk oleh WorkspaceStore)
    public AutomationNotificationKind NotificationKind { get; set; } = AutomationNotificationKind.None;
    public string WebhookUrl { get; set; } = string.Empty;
    public string TelegramBotToken { get; set; } = string.Empty;
    public string TelegramChatId { get; set; } = string.Empty;
    public bool NotifyOnFailureOnly { get; set; }

    public List<AutomationRunLog> RunLogs { get; set; } = [];

    [JsonIgnore]
    public bool HasNotificationConfigured => NotificationKind != AutomationNotificationKind.None;

    [JsonIgnore]
    public string NotificationBadgeText => NotificationKind switch
    {
        AutomationNotificationKind.Telegram => "Telegram",
        AutomationNotificationKind.Discord => "Discord",
        AutomationNotificationKind.CustomWebhook => "Webhook",
        _ => string.Empty
    };

    [JsonIgnore]
    public bool HasRunLogs => RunLogs.Count > 0;

    [JsonIgnore]
    public string RunHistoryHeader => $"Run History ({RunLogs.Count})";

    [JsonIgnore]
    public string LastRunDisplay => LastRunAt.HasValue
        ? LastRunAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
        : "Never";
}

public sealed class AutomationRunLog
{
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset FinishedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool Succeeded { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string NotificationStatus { get; set; } = string.Empty;

    [JsonIgnore]
    public string StatusBadgeText => Succeeded ? "OK" : "FAIL";

    [JsonIgnore]
    public string StatusForeground => Succeeded ? "#34d399" : "#f87171";

    [JsonIgnore]
    public string TimestampText => StartedAt.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    [JsonIgnore]
    public string DurationText => $"{Math.Max(0, (FinishedAt - StartedAt).TotalSeconds).ToString("0.0", CultureInfo.InvariantCulture)}s";

    [JsonIgnore]
    public bool HasNotificationStatus => !string.IsNullOrWhiteSpace(NotificationStatus);
}
