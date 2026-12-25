using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Agent;

public enum ToolRiskLevel
{
    ReadOnly,
    FileWrite,
    ShellSafe,
    ShellSensitive
}

// Evaluasi izin lokal (RequestReview / Auto / Turbo) untuk setiap pemanggilan tool
public static partial class PermissionPolicy
{
    public static ToolRiskLevel Classify(string toolName, string? commandText = null)
    {
        return toolName.ToLowerInvariant() switch
        {
            "read_file" or "list_directory" or "search_files" or "git_status" or "git_diff" or "update_plan" => ToolRiskLevel.ReadOnly,
            "write_file" or "edit_file" => ToolRiskLevel.FileWrite,
            "run_command" => IsSensitiveCommand(ExtractCommandText(commandText))
                ? ToolRiskLevel.ShellSensitive
                : ToolRiskLevel.ShellSafe,
            _ => ToolRiskLevel.ShellSensitive
        };
    }

    public static bool RequiresApproval(PermissionMode mode, ToolRiskLevel risk) => mode switch
    {
        PermissionMode.Turbo => false,
        PermissionMode.Auto => risk == ToolRiskLevel.ShellSensitive,
        _ => risk != ToolRiskLevel.ReadOnly
    };

    // Perintah berisiko tinggi (ShellSensitive) tidak boleh dilewati oleh persetujuan tingkat sesi
    public static bool CanUseSessionApproval(ToolRiskLevel risk) => risk != ToolRiskLevel.ShellSensitive;

    // Ekstrak nilai field "command" dari JSON argumen agar Unicode escape (mis. \u0072m) terdekode sebelum evaluasi
    private static string? ExtractCommandText(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return rawInput;
        }

        var trimmed = rawInput.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                if (JsonNode.Parse(trimmed) is JsonObject obj &&
                    obj["command"] is JsonValue val &&
                    val.TryGetValue<string>(out var parsedCmd))
                {
                    return parsedCmd;
                }
            }
            catch
            {
                // Bukan JSON valid — gunakan string mentah
            }
        }

        return rawInput;
    }

    private static bool IsSensitiveCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        // Hapus backtick escape PowerShell dan rapikan whitespace agar bypass sederhana tidak lolos
        var normalized = command.Replace("`", string.Empty);
        normalized = MultiWhitespaceRegex().Replace(normalized, " ");

        return DestructiveCommandRegex().IsMatch(normalized);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    [GeneratedRegex(
        @"(?i)(?:" +
        @"\brm\s+(?:-(?:[a-z]*r[a-z]*f[a-z]*|[a-z]*f[a-z]*r[a-z]*)|(?:-[rf]\s+-[rf])|(?:--recursive|--force)\b.*(?:--force|--recursive|-r|-f)\b)|" +
        @"\b(?:rmdir|rd)\s+(?:/[sq]\b|-[a-z]*r)|" +
        @"\b(?:del|erase)\s+/[sqf]\b|" +
        @"\b(?:remove-item|ri|rd|rm|del|erase)\b[^\r\n;|&]*-(?:r|rec|recurse|fo|force)\b|" +
        @"\bformat\s+[a-z]:|" +
        @"\bdiskpart\b|" +
        @"\breg(?:\.exe)?\s+(?:delete|add)\b|" +
        @"\bgit\s+push\b[^\r\n;|&]*(?:--force(?:-with-lease)?|\s-f(?:\s|$))|" +
        @"\bgit\s+reset\s+--hard\b|" +
        @"\bgit\s+clean\b[^\r\n;|&]*-[a-z]*f|" +
        @"\b(?:shutdown|restart-computer|stop-computer)\b|" +
        @"\bnetsh\b|" +
        @"\bsc(?:\.exe)?\s+(?:delete|stop)\b|" +
        @"\bchmod\b[^\r\n;|&]*\b777\b|" +
        @"\b(?:curl|wget|irm|invoke-restmethod|iwr|invoke-webrequest)\b[^\r\n]*\|\s*(?:sh|bash|zsh|iex|invoke-expression|powershell|pwsh)\b|" +
        @"\b(?:iex|invoke-expression)\b|" +
        @"\b(?:powershell|pwsh)(?:\.exe)?\b[^\r\n;|&]*-(?:enc|encodedcommand|ec|e)\s+[A-Za-z0-9+/=]{8,}" +
        @")",
        RegexOptions.None,
        matchTimeoutMilliseconds: 500)]
    private static partial Regex DestructiveCommandRegex();
}
