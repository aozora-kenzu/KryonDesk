using System.Text.Json.Nodes;

namespace KryonDesk.Core.Connectors;

// Server MCP Stdio (JSON-RPC 2.0) internal untuk mode `KryonDesk.exe --mcp-bridge`:
// Mengekspos seluruh Built-in Connectors aktif ke Antigravity CLI (agy) & GitHub Copilot CLI
// sambil tetap menyembunyikan aksi Off dan menegakkan approval Ask lewat Named Pipe ke host KryonDesk
public sealed class ConnectorMcpBridgeServer
{
    private readonly ConnectorManagerService _manager;
    private readonly Func<ConnectorApprovalRequest, CancellationToken, Task<bool>>? _approvalHandler;

    public ConnectorMcpBridgeServer(
        ConnectorManagerService manager,
        string? approvalPipeName = null,
        Func<ConnectorApprovalRequest, CancellationToken, Task<bool>>? customApprovalHandler = null)
    {
        _manager = manager;
        _approvalHandler = customApprovalHandler ?? (!string.IsNullOrWhiteSpace(approvalPipeName)
            ? (req, ct) => ConnectorApprovalPipeClient.RequestApprovalAsync(approvalPipeName, req, ct)
            : null);
    }

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var response = await HandleMessageAsync(line, cancellationToken).ConfigureAwait(false);
            if (response is not null)
            {
                await output.WriteLineAsync(response.ToJsonString()).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<JsonObject?> HandleMessageAsync(string jsonLine, CancellationToken cancellationToken = default)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(jsonLine);
        }
        catch
        {
            return BuildError(null, -32700, "Parse error");
        }

        if (root is not JsonObject req)
        {
            return BuildError(null, -32600, "Invalid Request");
        }

        var idNode = req["id"]?.DeepClone();
        var method = req["method"]?.GetValue<string>() ?? string.Empty;

        // JSON-RPC notifications (tanpa id) tidak mengembalikan respons
        if (idNode is null && method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return null;
        }

        return method switch
        {
            "initialize" => BuildResult(idNode, new JsonObject
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new JsonObject
                {
                    ["tools"] = new JsonObject { ["listChanged"] = false }
                },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = "kryondesk-connectors",
                    ["version"] = SystemServices.GitHubUpdateService.CurrentVersion
                }
            }),
            "ping" => BuildResult(idNode, new JsonObject()),
            "tools/list" => BuildToolsList(idNode),
            "tools/call" => await HandleToolCallAsync(idNode, req["params"] as JsonObject, cancellationToken).ConfigureAwait(false),
            _ => idNode is null ? null : BuildError(idNode, -32601, $"Method not found: {method}")
        };
    }

    private JsonObject BuildToolsList(JsonNode? idNode)
    {
        var connectors = _manager.LoadCatalogWithState();
        var exposed = _manager.GetExposedTools(connectors);

        var toolsArray = new JsonArray();
        foreach (var tool in exposed)
        {
            JsonNode schema;
            try
            {
                schema = JsonNode.Parse(tool.Action.InputSchemaJson) ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
            }
            catch
            {
                schema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
            }

            toolsArray.Add(new JsonObject
            {
                ["name"] = tool.FullToolName,
                ["description"] = $"[{tool.Config.Name}] {tool.Action.Title}: {tool.Action.Description}",
                ["inputSchema"] = schema,
                ["annotations"] = new JsonObject
                {
                    ["title"] = tool.Action.Title,
                    ["readOnlyHint"] = tool.Action.Category == Models.ConnectorActionCategory.Read,
                    ["destructiveHint"] = tool.Action.Category == Models.ConnectorActionCategory.WriteDelete
                }
            });
        }

        return BuildResult(idNode, new JsonObject { ["tools"] = toolsArray });
    }

    private async Task<JsonObject> HandleToolCallAsync(JsonNode? idNode, JsonObject? paramsObj, CancellationToken ct)
    {
        var toolName = paramsObj?["name"]?.GetValue<string>() ?? string.Empty;
        var argsJson = paramsObj?["arguments"]?.ToJsonString() ?? "{}";

        var connectors = _manager.LoadCatalogWithState();
        var exposed = _manager.GetExposedTools(connectors);
        var match = exposed.FirstOrDefault(t => t.FullToolName.Equals(toolName, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            return BuildResult(idNode, new JsonObject
            {
                ["isError"] = true,
                ["content"] = new JsonArray
                {
                    new JsonObject { ["type"] = "text", ["text"] = $"Connector tool '{toolName}' is unavailable or disabled." }
                }
            });
        }

        var exec = await _manager.ExecuteExposedToolAsync(match, argsJson, _approvalHandler, ct).ConfigureAwait(false);
        return BuildResult(idNode, new JsonObject
        {
            ["isError"] = exec.IsError,
            ["content"] = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = exec.Output }
            }
        });
    }

    private static JsonObject BuildResult(JsonNode? idNode, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = idNode,
        ["result"] = result
    };

    private static JsonObject BuildError(JsonNode? idNode, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = idNode,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };
}
