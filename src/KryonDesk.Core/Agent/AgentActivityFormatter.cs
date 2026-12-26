using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Agent;

// Memformat ringkasan aksi AI yang sedang berjalan dan detail input/output agar rapi & seragam dengan Antigravity
public static partial class AgentActivityFormatter
{
    private const int MaxOutputChars = 2200;

    private static readonly string[] KnownGerunds =
    [
        "Finding", "Viewing", "Searching", "Reading", "Editing", "Running",
        "Analyzing", "Listing", "Checking", "Writing", "Creating", "Updating",
        "Calling", "Thinking", "Inspecting", "Deleting"
    ];

    private static readonly string[] FileTitlePrefixes =
    [
        "Read File ", "View File ", "Viewing File ", "Reading File ",
        "Edit File ", "Editing File ", "Edited File ",
        "Write File ", "Writing File ", "Wrote File ",
        "Create File ", "Creating File ", "Created File ",
        "Delete File ", "Deleting File ", "Deleted File ",
        "Inspect File ", "Inspecting File ", "Analyze File ", "Analyzing File ", "Analyzed File ",
        "Read ", "View ", "Viewing ", "Reading ", "Viewed ",
        "Analyzed ", "Analyzing ", "Analyze ",
        "Edit ", "Editing ", "Edited ",
        "Write ", "Writing ", "Wrote ",
        "Create ", "Creating ", "Created ",
        "Delete ", "Deleting ", "Deleted ",
        "Inspect ", "Inspecting "
    ];

    private static readonly string[] DirTitlePrefixes =
    [
        "List Directory ", "Listing Directory ", "Listed Directory ",
        "List Dir ", "Listing Dir ", "List Files ", "Listing Files ",
        "List ", "Listing ", "Listed "
    ];

    public static string NormalizePathString(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return string.Empty;

        var cleaned = rawPath.Trim().Trim('"', '\'', '`');
        if (cleaned.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            // Hapus scheme "file://" saja agar file:///etc/hosts tetap jadi "/etc/hosts", sedangkan file:///C:/... jadi "/C:/..." lalu dinormalisasi di bawah
            cleaned = cleaned[7..];
        }

        if (cleaned.StartsWith("...", StringComparison.Ordinal))
        {
            cleaned = cleaned[3..].TrimStart('\\', '/');
        }

        cleaned = cleaned.Replace('\\', '/');

        // Normalisasi path Windows yang diawali slash dari Go/ACP (mis. "/C:/EnvStackUI/..." -> "C:/EnvStackUI/...")
        if (cleaned.Length >= 3 && cleaned[0] == '/' && char.IsLetter(cleaned[1]) && cleaned[2] == ':')
        {
            cleaned = cleaned[1..];
        }

        // Hapus akhiran line-range bila menempel di path (mis. "foo.cs#L1-50", "foo.cs:1-50", "foo.cs (lines 1-50)")
        cleaned = TrailingLineRangeRegex().Replace(cleaned, string.Empty).Trim();

        return cleaned;
    }

    public static bool IsTruncatedEllipsisToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var t = value.Trim();
        return t == "..." || t == ".." || t == "." || t.EndsWith("...", StringComparison.Ordinal);
    }

    public static string ExtractSafeFileName(string? rawPath)
    {
        var normalized = NormalizePathString(rawPath);
        if (string.IsNullOrWhiteSpace(normalized)) return string.Empty;

        var trimmed = normalized.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(trimmed)) return string.Empty;

        var name = Path.GetFileName(trimmed);
        if (IsTruncatedEllipsisToken(name)) return string.Empty;
        return name;
    }

    public static string FormatLiveAction(AgentStepItem? step, bool hasReasoning)
    {
        if (step is null)
        {
            return hasReasoning ? "Thinking..." : "Working...";
        }

        // Untuk aksi baca/edit file, tampilkan nama file bersih bila ada TargetPath atau full path / prefix "Read File ..."
        if (step.Kind is AgentStepKind.Read or AgentStepKind.Edit)
        {
            var fileName = ExtractSafeFileName(step.TargetPath);
            if (string.IsNullOrWhiteSpace(fileName) &&
                !string.IsNullOrWhiteSpace(step.Summary) &&
                (EmbeddedFullPathRegex().IsMatch(step.Summary) ||
                 step.Summary.StartsWith("Read File ", StringComparison.OrdinalIgnoreCase) ||
                 step.Summary.StartsWith("View File ", StringComparison.OrdinalIgnoreCase) ||
                 step.Summary.StartsWith("Viewing File ", StringComparison.OrdinalIgnoreCase) ||
                 step.Summary.StartsWith("Edit File ", StringComparison.OrdinalIgnoreCase) ||
                 step.Summary.StartsWith("Write File ", StringComparison.OrdinalIgnoreCase)))
            {
                fileName = ExtractSafeFileName(ExtractPathFromTitle(step.Summary));
            }
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                var liveVerb = step.Kind == AgentStepKind.Edit
                    ? ((step.Summary ?? string.Empty).StartsWith("Created", StringComparison.OrdinalIgnoreCase) ? "Creating" : "Editing")
                    : "Viewing";
                return $"{liveVerb} {fileName}";
            }
        }

        var raw = ReplaceEmbeddedFullPaths((step.Summary ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ')
            .Trim());

        while (raw.Contains("  ", StringComparison.Ordinal))
        {
            raw = raw.Replace("  ", " ", StringComparison.Ordinal);
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return step.Kind switch
            {
                AgentStepKind.Read => "Viewing files",
                AgentStepKind.Edit => "Editing files",
                AgentStepKind.Search => "Searching files",
                AgentStepKind.Git => "Checking Git",
                AgentStepKind.Mcp => "Calling MCP tool",
                AgentStepKind.Think => "Thinking...",
                _ => "Running command"
            };
        }

        if (raw.StartsWith("Viewing File ", StringComparison.OrdinalIgnoreCase))
        {
            raw = "Viewing " + raw[13..].TrimStart();
        }
        else if (raw.StartsWith("Read File ", StringComparison.OrdinalIgnoreCase))
        {
            raw = "Viewing " + raw[10..].TrimStart();
        }
        else if (raw.StartsWith("Edit File ", StringComparison.OrdinalIgnoreCase))
        {
            raw = "Editing " + raw[10..].TrimStart();
        }
        else if (raw.StartsWith("Write File ", StringComparison.OrdinalIgnoreCase))
        {
            raw = "Editing " + raw[11..].TrimStart();
        }

        string formatted;
        if (KnownGerunds.Any(g => raw.StartsWith(g, StringComparison.OrdinalIgnoreCase)))
        {
            formatted = raw;
        }
        else if (raw.StartsWith("Read ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Viewing " + raw[5..].TrimStart();
        }
        else if (raw.StartsWith("Checked ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Checking " + raw[8..].TrimStart();
        }
        else if (raw.StartsWith("Searched ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Searching " + raw[9..].TrimStart();
        }
        else if (raw.StartsWith("Analyzed ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Viewing " + raw[9..].TrimStart();
        }
        else if (raw.StartsWith("Viewed ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Viewing " + raw[7..].TrimStart();
        }
        else if (raw.StartsWith("Edit ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Editing " + raw[5..].TrimStart();
        }
        else if (raw.StartsWith("Edited ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Editing " + raw[7..].TrimStart();
        }
        else if (raw.StartsWith("Write ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Editing " + raw[6..].TrimStart();
        }
        else if (raw.StartsWith("Created ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Creating " + raw[8..].TrimStart();
        }
        else if (raw.StartsWith("Search ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Searching " + raw[7..].TrimStart();
        }
        else if (raw.StartsWith("List ", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("Listed ", StringComparison.OrdinalIgnoreCase))
        {
            var idx = raw.IndexOf(' ');
            formatted = "Finding " + raw[(idx + 1)..].TrimStart();
        }
        else if (raw.StartsWith("Run ", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("Ran ", StringComparison.OrdinalIgnoreCase))
        {
            var idx = raw.IndexOf(' ');
            formatted = "Running " + raw[(idx + 1)..].TrimStart();
        }
        else
        {
            formatted = step.Kind switch
            {
                AgentStepKind.Read => $"Viewing {raw}",
                AgentStepKind.Search => $"Searching {raw}",
                AgentStepKind.Edit => $"Editing {raw}",
                AgentStepKind.Git => $"Checking {raw}",
                AgentStepKind.Mcp => $"Calling {raw}",
                AgentStepKind.Think => "Thinking...",
                _ => $"Running {raw}"
            };
        }

        return formatted.Length > 68 ? formatted[..65].TrimEnd() + "..." : formatted;
    }

    public static string ShortenPathForDisplay(string rawPath)
    {
        var normalized = NormalizePathString(rawPath);
        if (string.IsNullOrWhiteSpace(normalized)) return string.Empty;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length > 4)
        {
            return string.Join('/', segments[^4..]);
        }
        if (segments.Length > 3 && (segments[0].Contains(':') || segments[0].Equals("users", StringComparison.OrdinalIgnoreCase)))
        {
            return string.Join('/', segments[^3..]);
        }

        return normalized;
    }

    // Format durasi manusiawi (contoh: 5.9s, 1m, 4m 5s)
    public static string FormatDuration(double seconds)
    {
        if (seconds < 60.0)
        {
            return $"{(seconds <= 0 ? 0.1 : seconds):0.#}s";
        }

        var total = (int)Math.Round(seconds);
        var mins = total / 60;
        var secs = total % 60;
        return secs == 0 ? $"{mins}m" : $"{mins}m {secs}s";
    }

    public static string ExtractPathFromInput(string? rawInputJson)
    {
        if (string.IsNullOrWhiteSpace(rawInputJson))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawInputJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return string.Empty;
            }

            // Cek properti path secara case-insensitive agar menangkap skema Antigravity (AbsolutePath, TargetFile, DirectoryPath, dll.)
            var pathKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "path", "file_path", "filepath", "target_path", "targetpath",
                "target_file", "targetfile", "absolute_path", "absolutepath",
                "directory_path", "directorypath", "search_path", "searchpath",
                "file", "uri", "file_uri", "fileuri"
            };

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (pathKeys.Contains(prop.Name) && prop.Value.ValueKind == JsonValueKind.String)
                {
                    var normalized = NormalizePathString(prop.Value.GetString());
                    if (!string.IsNullOrWhiteSpace(normalized) && !IsTruncatedEllipsisToken(normalized))
                    {
                        return normalized;
                    }
                }
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if ((prop.Name.Equals("paths", StringComparison.OrdinalIgnoreCase) ||
                     prop.Name.Equals("files", StringComparison.OrdinalIgnoreCase)) &&
                    prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var normalized = NormalizePathString(item.GetString());
                            if (!string.IsNullOrWhiteSpace(normalized) && !IsTruncatedEllipsisToken(normalized))
                            {
                                return normalized;
                            }
                        }
                    }
                }
            }
        }
        catch
        {
        }

        return string.Empty;
    }

    public static string ExtractPathFromTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return string.Empty;
        var trimmed = rawTitle.Trim();

        foreach (var prefix in FileTitlePrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = NormalizePathString(trimmed[prefix.Length..]);
                if (!string.IsNullOrWhiteSpace(rest) && !IsTruncatedEllipsisToken(rest))
                {
                    return rest;
                }
            }
        }

        foreach (var prefix in DirTitlePrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = NormalizePathString(trimmed[prefix.Length..]);
                if (!string.IsNullOrWhiteSpace(rest) && !IsTruncatedEllipsisToken(rest))
                {
                    return rest;
                }
            }
        }

        var pathMatch = EmbeddedFullPathRegex().Match(trimmed);
        if (pathMatch.Success)
        {
            var candidate = NormalizePathString(pathMatch.Value);
            if (!string.IsNullOrWhiteSpace(candidate) && !IsTruncatedEllipsisToken(candidate))
            {
                return candidate;
            }
        }

        return string.Empty;
    }

    // Klasifikasi jenis step ACP secara akurat agar perintah shell/PowerShell (mis. Write-Output) tidak salah dianggap Edit
    public static AgentStepKind ClassifyAcpToolKind(string? kind, string? title)
    {
        var k = (kind ?? string.Empty).Trim().ToLowerInvariant();
        var t = (title ?? string.Empty).Trim();

        switch (k)
        {
            case "execute":
            case "command":
            case "shell":
            case "bash":
            case "powershell":
            case "terminal":
                return IsGitShellCommand(t) ? AgentStepKind.Git : AgentStepKind.Command;

            case "edit":
            case "delete":
            case "move":
            case "write":
                return AgentStepKind.Edit;

            case "read":
            case "view":
                return AgentStepKind.Read;

            case "search":
            case "grep":
            case "find":
                return AgentStepKind.Search;

            case "think":
                return AgentStepKind.Think;

            case "fetch":
            case "mcp":
                return AgentStepKind.Mcp;
        }

        if (LooksLikeShellCommand(t))
        {
            return IsGitShellCommand(t) ? AgentStepKind.Git : AgentStepKind.Command;
        }

        var lower = t.ToLowerInvariant();
        if (!lower.Contains("write-output", StringComparison.Ordinal) &&
            !lower.Contains("write-host", StringComparison.Ordinal) &&
            (lower.Contains("edit", StringComparison.Ordinal) ||
             lower.Contains("write_file", StringComparison.Ordinal) ||
             lower.Contains("create_file", StringComparison.Ordinal) ||
             lower.Contains("replace_file", StringComparison.Ordinal) ||
             lower.Contains("delete_file", StringComparison.Ordinal) ||
             lower.StartsWith("write ", StringComparison.Ordinal) ||
             lower.StartsWith("create ", StringComparison.Ordinal) ||
             lower.StartsWith("delete ", StringComparison.Ordinal) ||
             lower.StartsWith("update ", StringComparison.Ordinal)))
        {
            return AgentStepKind.Edit;
        }

        if (lower.Contains("read", StringComparison.Ordinal) || lower.Contains("view", StringComparison.Ordinal))
        {
            return AgentStepKind.Read;
        }

        if (lower.Contains("search", StringComparison.Ordinal) ||
            lower.Contains("grep", StringComparison.Ordinal) ||
            lower.Contains("find", StringComparison.Ordinal) ||
            lower.Contains("list_dir", StringComparison.Ordinal))
        {
            return AgentStepKind.Search;
        }

        if (lower.Contains("git", StringComparison.Ordinal))
        {
            return AgentStepKind.Git;
        }

        return AgentStepKind.Command;
    }

    public static bool LooksLikeShellCommand(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        if (t.Contains(';') || t.Contains('|') || t.Contains("&&", StringComparison.Ordinal))
        {
            return true;
        }

        return t.StartsWith('$') ||
               t.StartsWith("git ", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("dotnet ", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("npm ", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("go ", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("python ", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("pwsh ", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("powershell ", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("cmd ", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("get-content", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("get-childitem", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("select-string", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("write-output", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("write-host", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("set-location", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGitShellCommand(string text)
    {
        var cmd = (text ?? string.Empty).Trim();
        var semiIdx = cmd.IndexOf(';');
        if ((cmd.StartsWith("Set-Location ", StringComparison.OrdinalIgnoreCase) ||
             cmd.StartsWith("cd ", StringComparison.OrdinalIgnoreCase)) &&
            semiIdx >= 0 && semiIdx + 1 < cmd.Length)
        {
            cmd = cmd[(semiIdx + 1)..].Trim();
        }

        return cmd.StartsWith("git ", StringComparison.OrdinalIgnoreCase) ||
               cmd.Contains("git --no-pager", StringComparison.OrdinalIgnoreCase) ||
               cmd.Contains("git status", StringComparison.OrdinalIgnoreCase) ||
               cmd.Contains("git diff", StringComparison.OrdinalIgnoreCase) ||
               cmd.Contains("git log", StringComparison.OrdinalIgnoreCase) ||
               cmd.Contains("git branch", StringComparison.OrdinalIgnoreCase) ||
               cmd.Contains("git show", StringComparison.OrdinalIgnoreCase);
    }

    public static string SummarizeCommand(string rawCommand)
    {
        var cmd = (rawCommand ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (cmd.Contains("  ", StringComparison.Ordinal))
        {
            cmd = cmd.Replace("  ", " ", StringComparison.Ordinal);
        }

        if (string.IsNullOrWhiteSpace(cmd))
        {
            return "Ran command";
        }

        // Hapus prefix Set-Location agar ringkasan fokus ke perintah utama
        var semiIdx = cmd.IndexOf(';');
        if (cmd.StartsWith("Set-Location ", StringComparison.OrdinalIgnoreCase) && semiIdx >= 0 && semiIdx + 1 < cmd.Length)
        {
            cmd = cmd[(semiIdx + 1)..].Trim();
        }

        var lower = cmd.ToLowerInvariant();
        if (lower.Contains("update_steps") || lower.Contains("update_plan")) return "Updated task steps";
        if (lower.Contains("git ") && lower.Contains(" diff")) return "Checked git diff";
        if (lower.Contains("git ") && lower.Contains(" status")) return "Checked git status";
        if (lower.Contains("git ") && lower.Contains(" log")) return "Checked git log";
        if (lower.Contains("git ") && lower.Contains(" branch")) return "Checked git branches";
        if (lower.Contains("git ") && lower.Contains(" show")) return "Checked git commit";
        if (lower.StartsWith("dotnet test", StringComparison.Ordinal)) return "Ran dotnet test";
        if (lower.StartsWith("dotnet build", StringComparison.Ordinal)) return "Ran dotnet build";
        if (lower.StartsWith("dotnet restore", StringComparison.Ordinal)) return "Ran dotnet restore";
        if (lower.StartsWith("dotnet publish", StringComparison.Ordinal)) return "Ran dotnet publish";
        if (lower.Contains("select-string", StringComparison.Ordinal)) return "Searched text via PowerShell";
        if (lower.Contains("get-content", StringComparison.Ordinal))
        {
            var extracted = ExtractQuotedFileName(cmd);
            return string.IsNullOrWhiteSpace(extracted) ? "Read file via PowerShell" : $"Read {extracted} via PowerShell";
        }
        if (lower.Contains("get-childitem", StringComparison.Ordinal)) return "Listed workspace files";
        if (lower.StartsWith("go test", StringComparison.Ordinal)) return "Ran go test";
        if (lower.StartsWith("npm test", StringComparison.Ordinal)) return "Ran npm test";
        if (lower.StartsWith("npm run build", StringComparison.Ordinal)) return "Ran npm run build";

        if (lower.StartsWith('$') ||
            lower.StartsWith("write-output", StringComparison.Ordinal) ||
            lower.StartsWith("write-host", StringComparison.Ordinal) ||
            cmd.Contains(';') ||
            cmd.Contains('|'))
        {
            return "Ran PowerShell command";
        }

        var cleaned = ReplaceEmbeddedFullPaths(cmd);
        return cleaned.Length > 64 ? cleaned[..61].TrimEnd() + "..." : cleaned;
    }

    private static string ExtractQuotedFileName(string command)
    {
        foreach (Match match in QuotedFilePathRegex().Matches(command))
        {
            var candidate = match.Groups[1].Value.Trim();
            if (candidate.Contains(' ')) continue;
            var fileName = ExtractSafeFileName(candidate);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                return fileName;
            }
        }
        return string.Empty;
    }

    public static string CleanStepSummary(string rawTitle, AgentStepKind kind, string? rawInputJson = null, string? locationPath = null)
    {
        var trimmed = (rawTitle ?? string.Empty).Trim();
        var inputPath = ExtractPathFromInput(rawInputJson);
        var effectivePath = !string.IsNullOrWhiteSpace(inputPath)
            ? inputPath
            : (!string.IsNullOrWhiteSpace(locationPath) ? NormalizePathString(locationPath) : ExtractPathFromTitle(trimmed));

        if (trimmed.Contains("update_steps", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("update_plan", StringComparison.OrdinalIgnoreCase))
        {
            return "Updated task steps";
        }

        if (kind is AgentStepKind.Read or AgentStepKind.Edit)
        {
            var verb = kind == AgentStepKind.Edit
                ? (trimmed.StartsWith("Create", StringComparison.OrdinalIgnoreCase) ? "Created"
                    : trimmed.StartsWith("Delete", StringComparison.OrdinalIgnoreCase) ? "Deleted" : "Edited")
                : (trimmed.StartsWith("Viewing", StringComparison.OrdinalIgnoreCase) ? "Viewing" : "Analyzed");

            var fileName = ExtractSafeFileName(effectivePath);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                return $"{verb} {fileName}";
            }
        }

        if (kind == AgentStepKind.Search)
        {
            foreach (var dirPrefix in DirTitlePrefixes)
            {
                if (trimmed.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var folderName = ExtractSafeFileName(effectivePath);
                    return string.IsNullOrWhiteSpace(folderName)
                        ? "Listed workspace files"
                        : $"Listed {folderName}";
                }
            }

            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                var cleanedSearch = ReplaceEmbeddedFullPaths(trimmed);
                return cleanedSearch.Length > 72 ? cleanedSearch[..69].TrimEnd() + "..." : cleanedSearch;
            }
        }

        if (kind is AgentStepKind.Git or AgentStepKind.Command && !string.IsNullOrWhiteSpace(trimmed))
        {
            if (LooksLikeShellCommand(trimmed) ||
                trimmed.Contains("git ", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Length > 72)
            {
                return SummarizeCommand(trimmed);
            }
        }

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return kind switch
            {
                AgentStepKind.Read => "Viewing file",
                AgentStepKind.Edit => "Editing file",
                AgentStepKind.Search => "Searching files",
                AgentStepKind.Git => "Checking Git",
                AgentStepKind.Mcp => "Calling MCP tool",
                _ => "Running command"
            };
        }

        var cleanFallback = ReplaceEmbeddedFullPaths(trimmed);
        return cleanFallback.Length > 72 ? cleanFallback[..69].TrimEnd() + "..." : cleanFallback;
    }

    public static (string FormattedDetails, string LineRange) FormatToolDetails(
        string? rawInputJson,
        string? rawOutputText,
        AgentStepKind kind,
        string? locationPath = null,
        int? locationLine = null)
    {
        var lines = new List<string>();
        var lineRange = string.Empty;
        int? startLineVal = null;
        int? endLineVal = null;
        var hasFileLine = false;

        if (!string.IsNullOrWhiteSpace(rawInputJson))
        {
            var trimmedInput = rawInputJson.Trim();
            if (trimmedInput.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmedInput);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        string? oldStr = null;
                        string? newStr = null;

                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            var key = prop.Name.ToLowerInvariant();
                            var val = prop.Value;

                            switch (key)
                            {
                                case "path" or "file_path" or "filepath" or "file" or "absolute_path" or "absolutepath" or "target_file" or "targetfile" or "target_path" or "targetpath" or "directory_path" or "directorypath" or "search_path" or "searchpath":
                                    var pathStr = val.ValueKind == JsonValueKind.String ? val.GetString() : val.GetRawText();
                                    if (!string.IsNullOrWhiteSpace(pathStr))
                                    {
                                        hasFileLine = true;
                                        lines.Add($"File    : {ShortenPathForDisplay(pathStr)}");
                                    }
                                    break;

                                case "paths" or "files":
                                    var pathsDisplay = FormatPathCollection(val);
                                    if (!string.IsNullOrWhiteSpace(pathsDisplay))
                                    {
                                        hasFileLine = true;
                                        lines.Add($"File    : {pathsDisplay}");
                                    }
                                    break;

                                case "view_range":
                                    if (val.ValueKind == JsonValueKind.Array && val.GetArrayLength() >= 2)
                                    {
                                        var arr = val.EnumerateArray().ToArray();
                                        if (arr[0].ValueKind == JsonValueKind.Number && arr[0].TryGetInt32(out var start) &&
                                            arr[1].ValueKind == JsonValueKind.Number && arr[1].TryGetInt32(out var end))
                                        {
                                            if (end < 0)
                                            {
                                                lineRange = "Full file";
                                                lines.Add("Lines   : Full file");
                                            }
                                            else
                                            {
                                                lineRange = $"L{start}-{end}";
                                                lines.Add($"Lines   : {start} - {end}");
                                            }
                                        }
                                    }
                                    break;

                                case "start_line" or "startline" or "offset":
                                    if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var sLine) && sLine > 0)
                                    {
                                        startLineVal = sLine;
                                    }
                                    break;

                                case "end_line" or "endline":
                                    if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var eLine) && eLine > 0)
                                    {
                                        endLineVal = eLine;
                                    }
                                    break;

                                case "pattern" or "query" or "glob":
                                    var q = val.ValueKind == JsonValueKind.String ? val.GetString() : val.GetRawText();
                                    if (!string.IsNullOrWhiteSpace(q))
                                    {
                                        lines.Add($"Search  : {q}");
                                    }
                                    break;

                                case "command" or "cmd" or "commandline" or "command_line":
                                    var cmd = val.ValueKind == JsonValueKind.String ? val.GetString() : val.GetRawText();
                                    if (!string.IsNullOrWhiteSpace(cmd))
                                    {
                                        lines.Add($"Command : {cmd.Trim()}");
                                    }
                                    break;

                                case "old_str" or "old_string" or "targetcontent" or "target_content":
                                    oldStr = val.ValueKind == JsonValueKind.String ? val.GetString() : val.GetRawText();
                                    break;

                                case "new_str" or "new_string" or "replacementcontent" or "replacement_content":
                                    newStr = val.ValueKind == JsonValueKind.String ? val.GetString() : val.GetRawText();
                                    break;

                                case "description" or "reason":
                                    var desc = val.ValueKind == JsonValueKind.String ? val.GetString() : val.GetRawText();
                                    if (!string.IsNullOrWhiteSpace(desc))
                                    {
                                        lines.Add($"Note    : {desc.Trim()}");
                                    }
                                    break;

                                default:
                                    var formattedVal = FormatScalarOrArray(val);
                                    if (!string.IsNullOrWhiteSpace(formattedVal))
                                    {
                                        var label = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(prop.Name.Replace('_', ' '));
                                        lines.Add($"{label,-8}: {formattedVal}");
                                    }
                                    break;
                            }
                        }

                        if (string.IsNullOrWhiteSpace(lineRange) && startLineVal.HasValue)
                        {
                            if (endLineVal.HasValue && endLineVal.Value >= startLineVal.Value)
                            {
                                lineRange = $"#L{startLineVal.Value}-{endLineVal.Value}";
                                lines.Add($"Lines   : {startLineVal.Value} - {endLineVal.Value}");
                            }
                            else
                            {
                                lineRange = $"#L{startLineVal.Value}";
                                lines.Add($"Lines   : {startLineVal.Value}");
                            }
                        }

                        if (oldStr is not null || newStr is not null)
                        {
                            var oldLines = string.IsNullOrEmpty(oldStr) ? 0 : oldStr.Split('\n').Length;
                            var newLines = string.IsNullOrEmpty(newStr) ? 0 : newStr.Split('\n').Length;
                            lines.Add($"Change  : Replaced {oldLines} line(s) -> {newLines} line(s)");
                        }
                    }
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    lines.Add(trimmedInput);
                }
            }
            else
            {
                lines.Add(trimmedInput);
            }
        }

        if (!hasFileLine && !string.IsNullOrWhiteSpace(locationPath))
        {
            lines.Insert(0, $"File    : {ShortenPathForDisplay(locationPath)}");
        }

        if (string.IsNullOrWhiteSpace(lineRange) && locationLine is > 0)
        {
            lineRange = $"#L{locationLine.Value}";
        }

        if (!string.IsNullOrWhiteSpace(rawOutputText))
        {
            var cleanOut = CleanOutputText(rawOutputText);
            if (!string.IsNullOrWhiteSpace(cleanOut))
            {
                if (lines.Count > 0)
                {
                    lines.Add(string.Empty);
                }
                lines.Add("Output:");
                lines.Add(cleanOut);
            }
        }

        return (string.Join('\n', lines), lineRange);
    }

    private static string ReplaceEmbeddedFullPaths(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return EmbeddedFullPathRegex().Replace(text, match =>
        {
            var fileName = ExtractSafeFileName(match.Value);
            return string.IsNullOrWhiteSpace(fileName) ? ShortenPathForDisplay(match.Value) : fileName;
        });
    }

    private static string FormatPathCollection(JsonElement val)
    {
        if (val.ValueKind == JsonValueKind.String)
        {
            return ShortenPathForDisplay(val.GetString() ?? string.Empty);
        }

        if (val.ValueKind == JsonValueKind.Array)
        {
            var items = new List<string>();
            foreach (var item in val.EnumerateArray())
            {
                var p = item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText();
                if (!string.IsNullOrWhiteSpace(p))
                {
                    items.Add(ShortenPathForDisplay(p));
                }
            }
            return string.Join(", ", items);
        }

        return ShortenPathForDisplay(val.GetRawText());
    }

    private static string FormatScalarOrArray(JsonElement val)
    {
        var raw = val.ValueKind switch
        {
            JsonValueKind.String => val.GetString() ?? string.Empty,
            JsonValueKind.Array => string.Join(", ", val.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText())),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => string.Empty,
            _ => val.GetRawText()
        };

        raw = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return raw.Length > 140 ? raw[..137] + "..." : raw;
    }

    private static string CleanOutputText(string raw)
    {
        var candidate = raw.Trim();
        if (candidate.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(candidate);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var sb = new StringBuilder();
                    foreach (var key in new[] { "output", "stdout", "stderr", "text", "content", "message", "result" })
                    {
                        if (doc.RootElement.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String)
                        {
                            var val = el.GetString();
                            if (!string.IsNullOrWhiteSpace(val))
                            {
                                if (sb.Length > 0) sb.AppendLine();
                                sb.Append(val.Trim());
                            }
                        }
                    }
                    if (sb.Length > 0)
                    {
                        candidate = sb.ToString();
                    }
                }
            }
            catch (JsonException) { }
        }

        candidate = AnsiEscapeRegex().Replace(candidate, string.Empty).Replace("\r\n", "\n").Trim();
        if (candidate.Length > MaxOutputChars)
        {
            return candidate[..MaxOutputChars].TrimEnd() + "\n... [truncated]";
        }
        return candidate;
    }

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]")]
    private static partial Regex AnsiEscapeRegex();

    [GeneratedRegex(@"(?:file:///?)?/?[A-Za-z]:[/\\][^\s""'<>|]+")]
    private static partial Regex EmbeddedFullPathRegex();

    [GeneratedRegex(@"(?:\s*\((?:lines?\s*)?\d+(?:\s*-\s*\d+)?\)|#L\d+(?:-\d+)?|:\d+(?:-\d+)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingLineRangeRegex();

    [GeneratedRegex(@"['""]([^'""]+?\.[A-Za-z0-9]{1,10})['""]")]
    private static partial Regex QuotedFilePathRegex();
}
