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
    public string AccountsDirectory { get; }
    public string AgyAccountsDirectory { get; }
    public string AttachmentsDirectory { get; }
    public string SoundsDirectory { get; }
    public string PortableCopilotExecutablePath => Path.Combine(BinDirectory, "copilot.exe");
    public string PortableAgyExecutablePath => Path.Combine(BinDirectory, "agy.exe");

    public string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public string ProvidersFile => Path.Combine(DataDirectory, "providers.json");
    public string AccountsFile => Path.Combine(DataDirectory, "accounts.json");
    public string ProjectsFile => Path.Combine(DataDirectory, "projects.json");
    public string SshHostsFile => Path.Combine(DataDirectory, "ssh-hosts.json");
    public string AutomationsFile => Path.Combine(DataDirectory, "automations.json");
    public string PluginsFile => Path.Combine(DataDirectory, "plugins.json");
    public string ConnectorsFile => Path.Combine(DataDirectory, "connectors.json");
    public string SkillsDirectory => Path.Combine(DataDirectory, "skills");
    public string MemoryDirectory => Path.Combine(DataDirectory, "memory");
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
        AccountsDirectory = Path.Combine(DataDirectory, "accounts");
        AgyAccountsDirectory = Path.Combine(AccountsDirectory, "agy");
        AttachmentsDirectory = Path.Combine(DataDirectory, "attachments");
        SoundsDirectory = Path.Combine(DataDirectory, "sounds");
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(ConversationsDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(UpdatesDirectory);
        Directory.CreateDirectory(BinDirectory);
        Directory.CreateDirectory(CopilotHomeDirectory);
        Directory.CreateDirectory(AccountsDirectory);
        Directory.CreateDirectory(AgyAccountsDirectory);
        Directory.CreateDirectory(AttachmentsDirectory);
        Directory.CreateDirectory(SoundsDirectory);
        Directory.CreateDirectory(SkillsDirectory);
        Directory.CreateDirectory(MemoryDirectory);
    }

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public string GetAgyAccountHomeDirectory(string? accountId)
    {
        var raw = string.IsNullOrWhiteSpace(accountId) ? "default" : accountId.Trim();
        var safe = SanitizeFileName(raw);
        if (string.IsNullOrWhiteSpace(safe))
        {
            throw new ArgumentException($"Invalid account ID '{accountId}'.", nameof(accountId));
        }

        return CombineContained(AgyAccountsDirectory, safe, nameof(accountId));
    }

    public string GetAgyAccountGeminiDirectory(string? accountId)
        => Path.Combine(GetAgyAccountHomeDirectory(accountId), ".gemini");

    public string GetConversationFile(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            throw new ArgumentException("Conversation ID cannot be empty.", nameof(conversationId));
        }

        var safe = SanitizeFileName(conversationId.Trim());
        if (string.IsNullOrWhiteSpace(safe))
        {
            throw new ArgumentException($"Invalid conversation ID '{conversationId}'.", nameof(conversationId));
        }

        return CombineContained(ConversationsDirectory, $"{safe}.json", nameof(conversationId));
    }

    public string GetDailyLogFile(DateTimeOffset date)
        => Path.Combine(LogsDirectory, $"kryondesk-{date:yyyyMMdd}.log");

    private static string CombineContained(string baseDirectory, string childName, string paramName)
    {
        var fullBase = Path.GetFullPath(baseDirectory);
        var basePrefix = fullBase.EndsWith(Path.DirectorySeparatorChar)
            ? fullBase
            : fullBase + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(fullBase, childName));
        if (!candidate.StartsWith(basePrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Resolved path escapes '{fullBase}'.", paramName);
        }

        return candidate;
    }

    private static string SanitizeFileName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Where(c => !invalid.Contains(c) && c != '/' && c != '\\').ToArray()).Trim();
        cleaned = cleaned.TrimEnd('.');
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or "..")
        {
            return string.Empty;
        }

        var dotIdx = cleaned.IndexOf('.');
        var stem = (dotIdx >= 0 ? cleaned[..dotIdx] : cleaned).Trim();
        if (WindowsReservedDeviceNames.Contains(stem))
        {
            return string.Empty;
        }

        return cleaned;
    }
}
