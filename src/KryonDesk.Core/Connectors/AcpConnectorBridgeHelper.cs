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

    public static bool HasActiveBridgeTools(
        IEnumerable<ConnectorConfig>? connectors,
        IEnumerable<McpPluginConfig>? plugins)
        => HasActiveConnectors(connectors) || (plugins is not null && plugins.Any(p => p.Enabled));

    public static ConnectorApprovalPipeServer? CreateTurnApprovalPipe(AgentRunContext ctx)
    {
        if (ctx.WorkspaceMode == WorkspaceMode.ChatOnly || !HasActiveBridgeTools(ctx.EnabledConnectors, ctx.EnabledPlugins))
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

            var isCustomMcp = !string.IsNullOrWhiteSpace(req.ConnectorId)
                              && req.ConnectorId.StartsWith("mcp:", StringComparison.OrdinalIgnoreCase);
            var toolTitle = isCustomMcp
                ? $"MCP {req.ConnectorName}: {req.ActionName}"
                : $"Connector {req.ConnectorName}: {req.ActionTitle} ({req.ActionName})";

            var decision = await ctx.OnApprovalRequested(new ToolApprovalRequest
            {
                ToolName = toolTitle,
                ArgumentsPreview = preview,
                RiskLevel = ToolRiskLevel.ShellSensitive
            }, ct).ConfigureAwait(false);

            return decision != ToolApprovalDecision.Deny;
        });
    }

    public static JsonObject? BuildBridgeMcpServerEntry(
        string approvalPipeName,
        string? executablePathOverride = null,
        string? approvalAuthToken = null)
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

        // Teruskan token rahasia approval pipe lewat environment variable, bukan argumen CLI
        var envArr = new JsonArray();
        if (!string.IsNullOrWhiteSpace(approvalAuthToken))
        {
            envArr.Add(new JsonObject
            {
                ["name"] = ConnectorApprovalPipeServer.AuthTokenEnvVar,
                ["value"] = approvalAuthToken
            });
        }

        return new JsonObject
        {
            ["name"] = BridgeServerName,
            ["command"] = command,
            ["args"] = argsArr,
            ["env"] = envArr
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
