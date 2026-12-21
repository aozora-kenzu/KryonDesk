namespace KryonDesk.Core.Storage;

// Resolver seluruh path portable relatif terhadap folder executable (<ExeDir>/data/)
public sealed class PortablePaths
{
    public string AppDirectory { get; }
    public string DataDirectory { get; }
    public string ConversationsDirectory { get; }
    public string LogsDirectory { get; }
    public string UpdatesDirectory { get; }
    public string BinDirectory { get; }
    public string CopilotHomeDirectory { get; }
    public string AttachmentsDirectory { get; }
    public string PortableCopilotExecutablePath => Path.Combine(BinDirectory, "copilot.exe");

    public string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public string ProvidersFile => Path.Combine(DataDirectory, "providers.json");
    public string ProjectsFile => Path.Combine(DataDirectory, "projects.json");
    public string SshHostsFile => Path.Combine(DataDirectory, "ssh-hosts.json");
    public string AutomationsFile => Path.Combine(DataDirectory, "automations.json");
    public string PluginsFile => Path.Combine(DataDirectory, "plugins.json");
    public string UsageFile => Path.Combine(DataDirectory, "usage.json");
    public string WindowStateFile => Path.Combine(DataDirectory, "window-state.json");
    public string SearchIndexFile => Path.Combine(DataDirectory, "search-index.db");

    public PortablePaths(string? baseDirectoryOverride = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(baseDirectoryOverride)
            ? AppContext.BaseDirectory
            : baseDirectoryOverride;

        AppDirectory = Path.GetFullPath(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        DataDirectory = Path.Combine(AppDirectory, "data");
        ConversationsDirectory = Path.Combine(DataDirectory, "conversations");
        LogsDirectory = Path.Combine(DataDirectory, "logs");
        UpdatesDirectory = Path.Combine(DataDirectory, "updates");
        BinDirectory = Path.Combine(DataDirectory, "bin");
        CopilotHomeDirectory = Path.Combine(DataDirectory, "copilot-home");
        AttachmentsDirectory = Path.Combine(DataDirectory, "attachments");
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(ConversationsDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(UpdatesDirectory);
        Directory.CreateDirectory(BinDirectory);
        Directory.CreateDirectory(CopilotHomeDirectory);
        Directory.CreateDirectory(AttachmentsDirectory);
    }

    public string GetConversationFile(string conversationId)
    {
        var safe = SanitizeFileName(conversationId);
        return Path.Combine(ConversationsDirectory, $"{safe}.json");
    }

    public string GetDailyLogFile(DateTimeOffset date)
        => Path.Combine(LogsDirectory, $"kryondesk-{date:yyyyMMdd}.log");

    private static string SanitizeFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(raw.Where(c => !invalid.Contains(c)).ToArray());
    }
}
