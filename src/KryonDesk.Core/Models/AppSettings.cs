namespace KryonDesk.Core.Models;

// Pengaturan aplikasi persisten di data/settings.json
public sealed class AppSettings
{
    public string DisplayName { get; set; } = "AKZ";
    public string? DefaultProviderId { get; set; }
    public string? DefaultModelId { get; set; }
    public ThinkingEffort DefaultThinkingEffort { get; set; } = ThinkingEffort.Medium;
    public Dictionary<string, ThinkingEffort> ModelEfforts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public WorkspaceMode DefaultWorkspaceMode { get; set; } = WorkspaceMode.Agent;
    public PermissionMode DefaultPermissionMode { get; set; } = PermissionMode.RequestReview;
    public string PreferredIdeCommand { get; set; } = "zed";
    public bool ForceSmoothAnimations { get; set; } = true;
    public bool ReducedMotion { get; set; }
    public bool AutoCheckUpdates { get; set; } = true;
    public int MaxAgentSteps { get; set; } = 15;
    public string SystemPromptOverride { get; set; } = string.Empty;
    public bool SidebarVisible { get; set; } = true;
    public double SidebarWidth { get; set; } = 0;
    public bool RightPanelVisible { get; set; }
    public double RightPanelWidth { get; set; } = 420;
    public bool EnableDesktopNotifications { get; set; } = true;
    public bool EnableNotificationSound { get; set; } = true;
    public bool NotifyOnlyWhenUnfocused { get; set; }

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
