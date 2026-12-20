namespace KryonDesk.Core.Models;

public enum DesktopNotificationKind
{
    AgentCompleted,
    ApprovalRequired,
    AutomationCompleted,
    Test
}

// Evaluasi kebijakan pengiriman toast Windows & audio notifikasi secara murni (dapat diuji unit test)
public static class NotificationPolicyEvaluator
{
    public static bool ShouldShowToast(AppSettings settings, bool isForeground, bool forceTest)
    {
        if (forceTest)
        {
            return true;
        }

        if (!settings.EnableDesktopNotifications)
        {
            return false;
        }

        return !settings.NotifyOnlyWhenUnfocused || !isForeground;
    }

    public static bool ShouldPlaySound(AppSettings settings, bool isForeground, bool forceTest)
    {
        if (forceTest)
        {
            return true;
        }

        if (!settings.EnableNotificationSound)
        {
            return false;
        }

        return !settings.NotifyOnlyWhenUnfocused || !isForeground;
    }

    public static string NormalizeToastText(string? value, string fallback, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var clean = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (clean.Contains("  ", StringComparison.Ordinal))
        {
            clean = clean.Replace("  ", " ", StringComparison.Ordinal);
        }

        if (maxLen <= 3)
        {
            return clean.Length <= maxLen ? clean : clean[..maxLen];
        }

        return clean.Length <= maxLen ? clean : clean[..(maxLen - 3)].TrimEnd() + "...";
    }
}
