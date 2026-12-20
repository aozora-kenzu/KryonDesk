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
            "read_file" or "list_directory" or "search_files" or "git_status" or "git_diff" => ToolRiskLevel.ReadOnly,
            "write_file" or "edit_file" => ToolRiskLevel.FileWrite,
            "run_command" => IsSensitiveCommand(commandText) ? ToolRiskLevel.ShellSensitive : ToolRiskLevel.ShellSafe,
            _ => ToolRiskLevel.ShellSensitive
        };
    }

    public static bool RequiresApproval(PermissionMode mode, ToolRiskLevel risk) => mode switch
    {
        PermissionMode.Turbo => false,
        PermissionMode.Auto => risk == ToolRiskLevel.ShellSensitive,
        _ => risk != ToolRiskLevel.ReadOnly
    };

    private static bool IsSensitiveCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        return DestructiveCommandRegex().IsMatch(command);
    }

    [GeneratedRegex(@"(?i)\b(rm\s+-rf|rmdir\s+/s|del\s+/[sqf]|remove-item\s+.*-recurse|format\s+[a-z]:|diskpart|reg\s+(delete|add)|git\s+push\s+.*--force|git\s+reset\s+--hard|shutdown|restart-computer|netsh|sc\s+(delete|stop)|chmod\s+777|curl\s+.*\|\s*(sh|bash|iex))\b")]
    private static partial Regex DestructiveCommandRegex();
}
