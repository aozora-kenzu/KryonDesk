using System.Text.Json.Serialization;

namespace KryonDesk.Core.Models;

public sealed record AppFontDefinition(
    string FamilyName,
    string DisplayName,
    string Subtitle);

// Katalog font monospace bawaan yang tertanam di Assets/Fonts/
public static class AppFontCatalog
{
    public const string DefaultFamilyName = "Ioskeley Mono";
    public const double DefaultChatFontSize = 13.0;
    public const double MinChatFontSize = 10.0;
    public const double MaxChatFontSize = 22.0;

    public static double NormalizeChatFontSize(double size)
    {
        if (double.IsNaN(size) || double.IsInfinity(size) || size <= 0.0)
        {
            return DefaultChatFontSize;
        }

        var clamped = Math.Clamp(size, MinChatFontSize, MaxChatFontSize);
        return Math.Round(clamped * 2.0, MidpointRounding.AwayFromZero) / 2.0;
    }

    public static IReadOnlyList<AppFontDefinition> BuiltInFonts { get; } =
    [
        new("Ioskeley Mono", "Ioskeley Mono", "Default · Light–Bold"),
        new("Cascadia Code", "Cascadia Code", "Regular · Italic · Bold"),
        new("Fira Code", "Fira Code", "Regular · Bold"),
        new("JetBrains Mono", "JetBrains Mono", "Regular · Italic · Bold"),
        new("Monaspace Neon Frozen", "Monaspace Neon", "Regular · Italic · Bold")
    ];

    public static AppFontDefinition Resolve(string? familyName)
    {
        if (!string.IsNullOrWhiteSpace(familyName))
        {
            var trimmed = familyName.Trim();
            foreach (var font in BuiltInFonts)
            {
                if (font.FamilyName.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                    font.DisplayName.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return font;
                }
            }
        }

        return BuiltInFonts[0];
    }

    public static string NormalizeFamilyName(string? familyName) => Resolve(familyName).FamilyName;
}

// Pengaturan aplikasi persisten di data/settings.json
public sealed class AppSettings
{
    public string DisplayName { get; set; } = "AKZ";
    public string FontFamily { get; set; } = AppFontCatalog.DefaultFamilyName;
    public double ChatFontSize { get; set; } = AppFontCatalog.DefaultChatFontSize;
    public IconColorMode IconColorMode { get; set; } = IconColorMode.Default;
    public ChatAppearanceSettings ChatAppearance { get; set; } = ChatAppearanceCatalog.CreateDefault();
    public List<CustomChatAppearancePreset> CustomChatPresets { get; set; } = [];
    public string? DefaultProviderId { get; set; }
    public string? DefaultModelId { get; set; }
    public ThinkingEffort DefaultThinkingEffort { get; set; } = ThinkingEffort.Medium;
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, ThinkingEffort> ModelEfforts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public WorkspaceMode DefaultWorkspaceMode { get; set; } = WorkspaceMode.Agent;
    public PermissionMode DefaultPermissionMode { get; set; } = PermissionMode.RequestReview;
    public string PreferredIdeCommand { get; set; } = "zed";
    public bool ForceSmoothAnimations { get; set; } = true;
    public bool ReducedMotion { get; set; }
    public bool AutoCheckUpdates { get; set; } = true;
    public bool AutoGenerateTitles { get; set; } = true;
    public int MaxAgentSteps { get; set; } = 15;
    public string SystemPromptOverride { get; set; } = string.Empty;
    public bool SidebarVisible { get; set; } = true;
    public double SidebarWidth { get; set; } = 0;
    public bool RightPanelVisible { get; set; }
    public double RightPanelWidth { get; set; } = 420;
    public bool EnableDesktopNotifications { get; set; } = true;
    public bool EnableNotificationSound { get; set; } = true;
    public bool NotifyOnlyWhenUnfocused { get; set; }
    public string NotificationSoundId { get; set; } = NotificationSoundCatalog.DefaultSoundId;
    public int NotificationVolume { get; set; } = 80;
    public string CustomNotificationSoundFileName { get; set; } = string.Empty;

    // Anggaran bulanan BYOK (0 = nonaktif), ambang batas peringatan (%), dan mata uang tampilan estimasi biaya
    public double MonthlyByokBudgetUsd { get; set; }
    public int BudgetAlertThresholdPercent { get; set; } = 80;
    public string DisplayCurrencyCode { get; set; } = Providers.CurrencyCatalog.DefaultCurrencyCode;
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, double> CurrencyRatesPerUsd { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset? CurrencyRatesUpdatedAt { get; set; }

    // Konfigurasi runtime global Antigravity CLI (agy.exe dipakai bersama oleh seluruh profil akun)
    public string AgyExecutablePath { get; set; } = string.Empty;
    public bool AgyUseSandbox { get; set; }
    public bool AgyDisableTelemetry { get; set; }
    public bool AgySetupBannerDismissed { get; set; }
}

// State ukuran & posisi jendela di data/window-state.json
public sealed class WindowState
{
    public double X { get; set; } = 120;
    public double Y { get; set; } = 70;
    public double Width { get; set; } = 1360;
    public double Height { get; set; } = 840;
    public bool IsMaximized { get; set; }
}

// Informasi pembaruan rilis dari GitHub Releases API
public sealed class UpdateInfo
{
    public bool IsUpdateAvailable { get; set; }
    public string CurrentVersion { get; set; } = string.Empty;
    public string LatestVersion { get; set; } = string.Empty;
    public string ReleaseTitle { get; set; } = string.Empty;
    public string ReleaseNotes { get; set; } = string.Empty;
    public string ReleasePageUrl { get; set; } = string.Empty;
    public string ExeDownloadUrl { get; set; } = string.Empty;
    public string Sha256DownloadUrl { get; set; } = string.Empty;
    public string ExpectedSha256 { get; set; } = string.Empty;
}

// Entri log aplikasi untuk Live Logs panel & file harian
public sealed class AppLogEntry
{
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public string Level { get; set; } = "INFO";
    public string Category { get; set; } = "App";
    public string Message { get; set; } = string.Empty;
}
