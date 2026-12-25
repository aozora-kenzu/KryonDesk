using System.Globalization;
using System.Text;
using System.Text.Json;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Automations;

// Pengirim notifikasi eksternal untuk hasil Automation (Telegram Bot API, Discord Webhook, atau Custom HTTPS Webhook)
public static class ExternalWebhookNotifier
{
    private const int MaxSummaryLength = 1800;

    public static bool ValidateHttpsWebhookUrl(string? rawUrl, out Uri? uri, out string error)
    {
        uri = null;
        var trimmed = (rawUrl ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            error = "Webhook URL is required.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) ||
            !parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(parsed.Host))
        {
            error = "Webhook URL must be a valid HTTPS URL.";
            return false;
        }

        uri = parsed;
        error = string.Empty;
        return true;
    }

    public static bool ValidateTelegramConfig(string? botToken, string? chatId, out string error)
    {
        var token = (botToken ?? string.Empty).Trim();
        var chat = (chatId ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(token))
        {
            error = "Telegram Bot Token is required.";
            return false;
        }
        if (!token.Contains(':', StringComparison.Ordinal) ||
            token.Any(ch => char.IsWhiteSpace(ch) || ch is '/' or '?' or '#' or '@'))
        {
            error = "Telegram Bot Token format is invalid.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(chat) || chat.Any(char.IsWhiteSpace))
        {
            error = "Telegram Chat ID is required and cannot contain whitespace.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static string BuildTelegramPayloadJson(
        string chatId,
        string automationName,
        bool succeeded,
        string summary,
        double durationSeconds)
    {
        var status = succeeded ? "SUCCEEDED" : "FAILED";
        var clipped = Truncate(summary, MaxSummaryLength);
        var duration = durationSeconds.ToString("0.0", CultureInfo.InvariantCulture);
        var text = $"KryonDesk Automation [{status}]\nTask: {automationName}\nDuration: {duration}s\n\n{clipped}";

        return JsonSerializer.Serialize(new
        {
            chat_id = chatId.Trim(),
            text
        });
    }

    public static string BuildDiscordPayloadJson(
        string automationName,
        bool succeeded,
        string summary,
        double durationSeconds)
    {
        var status = succeeded ? "Succeeded" : "Failed";
        var clipped = Truncate(summary, MaxSummaryLength);
        var duration = durationSeconds.ToString("0.0", CultureInfo.InvariantCulture);

        return JsonSerializer.Serialize(new
        {
            embeds = new[]
            {
                new
                {
                    title = $"Automation {status}: {automationName}",
                    description = string.IsNullOrWhiteSpace(clipped) ? "(No output)" : clipped,
                    color = succeeded ? 3462041 : 16282001,
                    footer = new
                    {
                        text = $"KryonDesk Automation · {duration}s"
                    }
                }
            }
        });
    }

    public static string BuildCustomWebhookPayloadJson(
        string automationName,
        bool succeeded,
        string summary,
        double durationSeconds,
        DateTimeOffset finishedAt)
    {
        return JsonSerializer.Serialize(new
        {
            source = "KryonDesk",
            automation = automationName,
            succeeded,
            durationSeconds = Math.Round(durationSeconds, 2),
            finishedAt = finishedAt.ToString("O", CultureInfo.InvariantCulture),
            summary = Truncate(summary, MaxSummaryLength)
        });
    }

    public static async Task<(bool Sent, string DeliveryStatus)> SendAsync(
        HttpClient httpClient,
        AutomationTask task,
        AutomationRunLog runLog,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(runLog);

        if (task.NotificationKind == AutomationNotificationKind.None)
        {
            return (false, string.Empty);
        }

        if (task.NotifyOnFailureOnly && runLog.Succeeded)
        {
            return (false, "Skipped (failure-only)");
        }

        var durationSeconds = Math.Max(0.0, (runLog.FinishedAt - runLog.StartedAt).TotalSeconds);
        string endpointUrl;
        string payloadJson;
        string channelName;

        switch (task.NotificationKind)
        {
            case AutomationNotificationKind.Telegram:
                if (!ValidateTelegramConfig(task.TelegramBotToken, task.TelegramChatId, out var tgErr))
                {
                    return (false, $"Invalid config: {tgErr}");
                }
                endpointUrl = $"https://api.telegram.org/bot{task.TelegramBotToken.Trim()}/sendMessage";
                payloadJson = BuildTelegramPayloadJson(task.TelegramChatId, task.Name, runLog.Succeeded, runLog.Summary, durationSeconds);
                channelName = "Telegram";
                break;

            case AutomationNotificationKind.Discord:
                if (!ValidateHttpsWebhookUrl(task.WebhookUrl, out var discordUri, out var dErr) || discordUri is null)
                {
                    return (false, $"Invalid config: {dErr}");
                }
                endpointUrl = discordUri.AbsoluteUri;
                payloadJson = BuildDiscordPayloadJson(task.Name, runLog.Succeeded, runLog.Summary, durationSeconds);
                channelName = "Discord";
                break;

            case AutomationNotificationKind.CustomWebhook:
                if (!ValidateHttpsWebhookUrl(task.WebhookUrl, out var customUri, out var cErr) || customUri is null)
                {
                    return (false, $"Invalid config: {cErr}");
                }
                endpointUrl = customUri.AbsoluteUri;
                payloadJson = BuildCustomWebhookPayloadJson(task.Name, runLog.Succeeded, runLog.Summary, durationSeconds, runLog.FinishedAt);
                channelName = "Webhook";
                break;

            default:
                return (false, string.Empty);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            using var content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
            using var response = await httpClient.PostAsync(endpointUrl, content, timeoutCts.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return (true, $"Sent via {channelName}");
            }

            return (false, $"Delivery failed: HTTP {(int)response.StatusCode}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, $"Delivery timeout ({channelName})");
        }
        catch (Exception ex)
        {
            // Hindari membocorkan token Telegram / URL webhook mentah dalam pesan error
            var safeMessage = ScrubSensitiveFragments(ex.Message, task.TelegramBotToken, task.WebhookUrl);
            return (false, $"Delivery error: {safeMessage}");
        }
    }

    private static string ScrubSensitiveFragments(string message, string? token, string? url)
    {
        var result = message ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(token))
        {
            result = result.Replace(token.Trim(), "[REDACTED]", StringComparison.Ordinal);
        }
        if (!string.IsNullOrWhiteSpace(url))
        {
            result = result.Replace(url.Trim(), "[REDACTED]", StringComparison.OrdinalIgnoreCase);
        }
        return result;
    }

    private static string Truncate(string? text, int maxLen)
    {
        var value = (text ?? string.Empty).Trim();
        return value.Length <= maxLen ? value : value[..maxLen] + "...";
    }
}
