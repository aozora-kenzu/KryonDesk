using System.Text.Json.Nodes;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Connectors;

// Helper bersama untuk menyuntikkan `--mcp-bridge` ke ACP `mcpServers` (Antigravity CLI & GitHub Copilot CLI)
// serta menjembatani approval `Ask` dari subproses bridge ke UI host KryonDesk via Named Pipe
public static class AcpConnectorBridgeHelper
{
    public const string BridgeServerName = "kryondesk-connectors";

    public static bool HasActiveConnectors(IEnumerable<ConnectorConfig>? connectors)
        => connectors is not null && connectors.Any(c => c.IsInstalled && c.Enabled && c.IsConnected);

    public static ConnectorApprovalPipeServer? CreateTurnApprovalPipe(AgentRunContext ctx)
    {
        if (ctx.WorkspaceMode == WorkspaceMode.ChatOnly || !HasActiveConnectors(ctx.EnabledConnectors))
        {
            return null;
        }

        return new ConnectorApprovalPipeServer(async (req, ct) =>
        {
            if (ctx.OnApprovalRequested is null)
            {
                return false;
            }

            var preview = string.IsNullOrWhiteSpace(req.ArgumentsJson) ? "{}" : req.ArgumentsJson;
            if (preview.Length > 500) preview = preview[..500] + "...";

            var decision = await ctx.OnApprovalRequested(new ToolApprovalRequest
            {
                ToolName = $"Connector {req.ConnectorName}: {req.ActionTitle} ({req.ActionName})",
                ArgumentsPreview = preview,
                RiskLevel = ToolRiskLevel.ShellSensitive
            }, ct).ConfigureAwait(false);

            return decision != ToolApprovalDecision.Deny;
        });
    }

    public static JsonObject? BuildBridgeMcpServerEntry(string approvalPipeName, string? executablePathOverride = null)
    {
        if (string.IsNullOrWhiteSpace(approvalPipeName))
        {
            return null;
        }

        var (command, baseArgs) = ResolveBridgeCommand(executablePathOverride);
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var argsArr = new JsonArray();
        foreach (var a in baseArgs) argsArr.Add(a);
        argsArr.Add("--mcp-bridge");
        argsArr.Add("--approval-pipe");
        argsArr.Add(approvalPipeName);

        return new JsonObject
        {
            ["name"] = BridgeServerName,
            ["command"] = command,
            ["args"] = argsArr,
            ["env"] = new JsonArray()
        };
    }

    public static (string Command, string[] BaseArgs) ResolveBridgeCommand(string? executablePathOverride = null)
    {
        var candidate = !string.IsNullOrWhiteSpace(executablePathOverride)
            ? executablePathOverride.Trim()
            : Environment.ProcessPath ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(candidate))
        {
            var fileName = Path.GetFileName(candidate);
            if (!fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
                !fileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                return (candidate, []);
            }
        }

        // Fallback saat berjalan di bawah `dotnet` (mis. development/debug)
        var localExe = Path.Combine(AppContext.BaseDirectory, "KryonDesk.exe");
        if (File.Exists(localExe))
        {
            return (localExe, []);
        }

        var localDll = Path.Combine(AppContext.BaseDirectory, "KryonDesk.dll");
        if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(localDll))
        {
            return (candidate, [localDll]);
        }

        return (string.Empty, []);
    }
}
