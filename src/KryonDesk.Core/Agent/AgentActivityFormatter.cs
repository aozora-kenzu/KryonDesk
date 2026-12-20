using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Agent;

// Memformat ringkasan aksi AI yang sedang berjalan dan detail input/output agar rapi & mudah dibaca
public static partial class AgentActivityFormatter
{
    private const int MaxOutputChars = 2200;

    private static readonly string[] KnownGerunds =
    [
        "Finding", "Viewing", "Searching", "Reading", "Editing", "Running",
        "Analyzing", "Listing", "Checking", "Writing", "Creating", "Updating",
        "Calling", "Thinking", "Inspecting", "Deleting"
    ];

    public static string FormatLiveAction(AgentStepItem? step, bool hasReasoning)
    {
        if (step is null)
        {
            return hasReasoning ? "Thinking..." : "Working...";
        }

        var raw = (step.Summary ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ')
            .Trim();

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

        string formatted;
        if (KnownGerunds.Any(g => raw.StartsWith(g, StringComparison.OrdinalIgnoreCase)))
        {
            formatted = raw;
        }
        else if (raw.StartsWith("Read ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Viewing " + raw[5..].TrimStart();
        }
        else if (raw.StartsWith("Edit ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Editing " + raw[5..].TrimStart();
        }
        else if (raw.StartsWith("Write ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Editing " + raw[6..].TrimStart();
        }
        else if (raw.StartsWith("Search ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Searching " + raw[7..].TrimStart();
        }
        else if (raw.StartsWith("List ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Finding " + raw[5..].TrimStart();
        }
        else if (raw.StartsWith("Run ", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "Running " + raw[4..].TrimStart();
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
        if (string.IsNullOrWhiteSpace(rawPath)) return string.Empty;

        var cleaned = rawPath.Trim().Trim('"', '\'');
        if (cleaned.StartsWith("...", StringComparison.Ordinal))
        {
            cleaned = cleaned[3..].TrimStart('\\', '/');
        }

        var normalized = cleaned.Replace('\\', '/');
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

    public static string CleanStepSummary(string rawTitle, AgentStepKind kind)
    {
        var trimmed = (rawTitle ?? string.Empty).Trim();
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

        // Bersihkan prefix path panjang/terpotong seperti "Viewing ...ckUI\www\apps_build\MeNote\frontend\src\App.tsx"
        foreach (var verb in new[] { "Viewing ", "Reading ", "Editing ", "Writing ", "Inspecting " })
        {
            if (trimmed.StartsWith(verb, StringComparison.OrdinalIgnoreCase))
            {
                var rest = trimmed[verb.Length..].Trim();
                if (rest.Contains('\\') || rest.Contains('/'))
                {
                    return verb + ShortenPathForDisplay(rest);
                }
            }
        }

        return trimmed.Length > 92 ? trimmed[..89].TrimEnd() + "..." : trimmed;
    }

    public static (string FormattedDetails, string LineRange) FormatToolDetails(
        string? rawInputJson,
        string? rawOutputText,
        AgentStepKind kind)
    {
        var lines = new List<string>();
        var lineRange = string.Empty;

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
                                case "path" or "file_path" or "file":
                                    var pathStr = val.ValueKind == JsonValueKind.String ? val.GetString() : val.GetRawText();
                                    if (!string.IsNullOrWhiteSpace(pathStr))
                                    {
                                        lines.Add($"File    : {ShortenPathForDisplay(pathStr)}");
                                    }
                                    break;

                                case "paths":
                                    var pathsDisplay = FormatPathCollection(val);
                                    if (!string.IsNullOrWhiteSpace(pathsDisplay))
                                    {
                                        lines.Add($"File    : {pathsDisplay}");
                                    }
                                    break;

                                case "view_range":
                                    if (val.ValueKind == JsonValueKind.Array && val.GetArrayLength() >= 2)
                                    {
                                        var arr = val.EnumerateArray().ToArray();
                                        if (arr[0].TryGetInt32(out var start) && arr[1].TryGetInt32(out var end))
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

                                case "pattern" or "query" or "glob":
                                    var q = val.ValueKind == JsonValueKind.String ? val.GetString() : val.GetRawText();
                                    if (!string.IsNullOrWhiteSpace(q))
                                    {
                                        lines.Add($"Search  : {q}");
                                    }
                                    break;

                                case "command" or "cmd":
                                    var cmd = val.ValueKind == JsonValueKind.String ? val.GetString() : val.GetRawText();
                                    if (!string.IsNullOrWhiteSpace(cmd))
                                    {
                                        lines.Add($"Command : {cmd.Trim()}");
                                    }
                                    break;

                                case "old_str" or "old_string":
                                    oldStr = val.ValueKind == JsonValueKind.String ? val.GetString() : val.GetRawText();
                                    break;

                                case "new_str" or "new_string":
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

                        if (oldStr is not null || newStr is not null)
                        {
                            var oldLines = string.IsNullOrEmpty(oldStr) ? 0 : oldStr.Split('\n').Length;
                            var newLines = string.IsNullOrEmpty(newStr) ? 0 : newStr.Split('\n').Length;
                            lines.Add($"Change  : Replaced {oldLines} line(s) -> {newLines} line(s)");
                        }
                    }
                }
                catch (JsonException)
                {
                    lines.Add(trimmedInput);
                }
            }
            else
            {
                lines.Add(trimmedInput);
            }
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
}
