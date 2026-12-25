using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using KryonDesk.Core.Mcp;
using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;

namespace KryonDesk.Core.Connectors;

// Server MCP Stdio (JSON-RPC 2.0) internal untuk mode `KryonDesk.exe --mcp-bridge`:
// Mengekspos seluruh Built-in Connectors dan Custom MCP Plugins aktif ke Antigravity CLI (agy) & GitHub Copilot CLI
// sambil tetap menyembunyikan aksi Off dan menegakkan approval Ask lewat Named Pipe ke host KryonDesk
public sealed class ConnectorMcpBridgeServer : IDisposable
{
    private sealed record ExposedCustomMcpTool(
        string FullToolName,
        McpPluginConfig Plugin,
        McpToolDefinition Tool,
        ConnectorActionPermission EffectivePermission);

    private readonly ConnectorManagerService _manager;
    private readonly WorkspaceStore _store;
    private readonly Func<ConnectorApprovalRequest, CancellationToken, Task<bool>>? _approvalHandler;
    private readonly ConcurrentDictionary<string, List<McpToolDefinition>> _discoveredToolsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _mcpClientLock = new();
    private McpClientService? _mcpClient;
    private bool _ownsMcpClient;
    private bool _disposed;

    public ConnectorMcpBridgeServer(
        ConnectorManagerService manager,
        string? approvalPipeName = null,
        Func<ConnectorApprovalRequest, CancellationToken, Task<bool>>? customApprovalHandler = null,
        McpClientService? mcpClient = null,
        WorkspaceStore? store = null,
        string? approvalAuthToken = null)
    {
        _manager = manager;
        _store = store ?? manager.Store;
        _mcpClient = mcpClient;
        _approvalHandler = customApprovalHandler ?? (!string.IsNullOrWhiteSpace(approvalPipeName)
            ? (req, ct) => ConnectorApprovalPipeClient.RequestApprovalAsync(approvalPipeName, req, ct, approvalAuthToken)
            : null);
    }

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        try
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
        finally
        {
            DisposeOwnedMcpClient();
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
        if (!TryGetJsonString(req["method"], out var method) || string.IsNullOrWhiteSpace(method))
        {
            return BuildError(idNode, -32600, "Invalid Request: 'method' must be a non-empty string.");
        }

        // JSON-RPC notifications (tanpa id) tidak mengembalikan respons
        if (idNode is null && method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            JsonObject? paramsObj = null;
            if (req.TryGetPropertyValue("params", out var paramsNode) && paramsNode is not null)
            {
                if (paramsNode is not JsonObject parsedParams)
                {
                    return BuildError(idNode, -32600, "Invalid Request: 'params' must be an object.");
                }
                paramsObj = parsedParams;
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
                "tools/list" => await BuildToolsListAsync(idNode, cancellationToken).ConfigureAwait(false),
                "tools/call" => await HandleToolCallAsync(idNode, paramsObj, cancellationToken).ConfigureAwait(false),
                _ => idNode is null ? null : BuildError(idNode, -32601, $"Method not found: {method}")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            return BuildError(idNode, -32600, $"Invalid Request: {_store.Redactor.Redact(ex.Message)}");
        }
        catch (Exception ex)
        {
            return BuildError(idNode, -32603, $"Internal error: {_store.Redactor.Redact(ex.Message)}");
        }
    }

    private static bool TryGetJsonString(JsonNode? node, out string value)
    {
        if (node is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var s) && s is not null)
        {
            value = s;
            return true;
        }

        value = string.Empty;
        return false;
    }

    public static string BuildMcpPluginToolName(McpPluginConfig plugin, McpToolDefinition tool)
    {
        var pluginToken = SanitizeToken(string.IsNullOrWhiteSpace(plugin.Name) ? plugin.Id : plugin.Name, "plugin");
        var toolToken = SanitizeToken(tool.Name, "tool");
        return $"mcp__{pluginToken}__{toolToken}";
    }

    private async Task<JsonObject> BuildToolsListAsync(JsonNode? idNode, CancellationToken ct)
    {
        var connectors = _manager.LoadCatalogWithState();
        var exposedConnectors = _manager.GetExposedTools(connectors);

        var toolsArray = new JsonArray();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var tool in exposedConnectors)
        {
            usedNames.Add(tool.FullToolName);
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
                    ["readOnlyHint"] = tool.Action.Category == ConnectorActionCategory.Read,
                    ["destructiveHint"] = tool.Action.Category == ConnectorActionCategory.WriteDelete
                }
            });
        }

        // Ekspos juga tool dari custom MCP plugins (Stdio & HTTP) dengan kebijakan izin independen
        var exposedMcpTools = await GetExposedCustomMcpToolsAsync(usedNames, allowLiveDiscovery: true, ct).ConfigureAwait(false);
        foreach (var mcpTool in exposedMcpTools)
        {
            JsonNode schema;
            try
            {
                schema = JsonNode.Parse(string.IsNullOrWhiteSpace(mcpTool.Tool.InputSchemaJson)
                    ? "{\"type\":\"object\",\"properties\":{}}"
                    : mcpTool.Tool.InputSchemaJson)
                    ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
            }
            catch
            {
                schema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
            }

            var category = ConnectorPolicyEvaluator.ClassifyMcpTool(mcpTool.Tool);
            toolsArray.Add(new JsonObject
            {
                ["name"] = mcpTool.FullToolName,
                ["description"] = $"[MCP: {mcpTool.Plugin.Name}] {mcpTool.Tool.Description}",
                ["inputSchema"] = schema,
                ["annotations"] = new JsonObject
                {
                    ["title"] = mcpTool.Tool.Name,
                    ["readOnlyHint"] = category == ConnectorActionCategory.Read,
                    ["destructiveHint"] = category == ConnectorActionCategory.WriteDelete
                }
            });
        }

        return BuildResult(idNode, new JsonObject { ["tools"] = toolsArray });
    }

    private async Task<JsonObject> HandleToolCallAsync(JsonNode? idNode, JsonObject? paramsObj, CancellationToken ct)
    {
        if (!TryGetJsonString(paramsObj?["name"], out var toolName) || string.IsNullOrWhiteSpace(toolName))
        {
            return BuildError(idNode, -32600, "Invalid Request: params.name must be a non-empty string.");
        }

        var argsJson = paramsObj?["arguments"]?.ToJsonString() ?? "{}";

        var connectors = _manager.LoadCatalogWithState();
        var exposedConnectors = _manager.GetExposedTools(connectors);
        var connectorMatch = exposedConnectors.FirstOrDefault(t => t.FullToolName.Equals(toolName, StringComparison.OrdinalIgnoreCase));

        if (connectorMatch is not null)
        {
            var exec = await _manager.ExecuteExposedToolAsync(connectorMatch, argsJson, _approvalHandler, ct).ConfigureAwait(false);
            return BuildToolCallResult(idNode, exec.IsError, exec.Output);
        }

        var usedNames = new HashSet<string>(exposedConnectors.Select(t => t.FullToolName), StringComparer.OrdinalIgnoreCase);
        var exposedMcpTools = await GetExposedCustomMcpToolsAsync(usedNames, allowLiveDiscovery: false, ct).ConfigureAwait(false);
        var mcpMatch = exposedMcpTools.FirstOrDefault(t => t.FullToolName.Equals(toolName, StringComparison.OrdinalIgnoreCase));

        if (mcpMatch is null)
        {
            // Bila belum pernah melakukan tools/list di proses ini, coba discovery langsung untuk plugin yang DiscoveredTools-nya kosong
            var usedNamesRetry = new HashSet<string>(exposedConnectors.Select(t => t.FullToolName), StringComparer.OrdinalIgnoreCase);
            exposedMcpTools = await GetExposedCustomMcpToolsAsync(usedNamesRetry, allowLiveDiscovery: true, ct).ConfigureAwait(false);
            mcpMatch = exposedMcpTools.FirstOrDefault(t => t.FullToolName.Equals(toolName, StringComparison.OrdinalIgnoreCase));
        }

        if (mcpMatch is null)
        {
            return BuildToolCallResult(idNode, isError: true, $"Connector or MCP tool '{toolName}' is unavailable or disabled.");
        }

        // Re-evaluasi kebijakan izin terbaru secara dinamis agar perubahan user langsung berlaku
        var effectivePermission = ConnectorPolicyEvaluator.GetEffectivePermission(mcpMatch.Plugin, mcpMatch.Tool);
        if (!ConnectorPolicyEvaluator.ShouldExposeTool(effectivePermission))
        {
            return BuildToolCallResult(idNode, isError: true, $"MCP tool '{mcpMatch.Tool.Name}' on plugin '{mcpMatch.Plugin.Name}' is turned Off.");
        }

        if (ConnectorPolicyEvaluator.RequiresUserApproval(effectivePermission))
        {
            if (_approvalHandler is null)
            {
                return BuildToolCallResult(idNode, isError: true, $"MCP tool '{mcpMatch.Tool.Name}' on plugin '{mcpMatch.Plugin.Name}' requires user approval, but no approval handler is available.");
            }

            var approvalReq = new ConnectorApprovalRequest(
                $"mcp:{mcpMatch.Plugin.Id}",
                mcpMatch.Plugin.Name,
                mcpMatch.Tool.Name,
                mcpMatch.Tool.Name,
                string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);

            var approved = await _approvalHandler(approvalReq, ct).ConfigureAwait(false);
            if (!approved)
            {
                return BuildToolCallResult(idNode, isError: true, $"User denied MCP tool '{mcpMatch.Plugin.Name}.{mcpMatch.Tool.Name}'.");
            }
        }

        var client = GetOrCreateMcpClient();
        var (isError, output) = await client.CallToolAsync(mcpMatch.Plugin, mcpMatch.Tool.Name, argsJson, ct).ConfigureAwait(false);
        return BuildToolCallResult(idNode, isError, output);
    }

    private async Task<List<ExposedCustomMcpTool>> GetExposedCustomMcpToolsAsync(
        HashSet<string> usedNames,
        bool allowLiveDiscovery,
        CancellationToken ct)
    {
        var result = new List<ExposedCustomMcpTool>();
        List<McpPluginConfig> plugins;
        try
        {
            plugins = _store.LoadPlugins();
        }
        catch
        {
            return result;
        }

        foreach (var plugin in plugins.Where(p => p.Enabled))
        {
            var tools = plugin.DiscoveredTools;
            if ((tools is null || tools.Count == 0) && !string.IsNullOrWhiteSpace(plugin.Id))
            {
                if (_discoveredToolsCache.TryGetValue(plugin.Id, out var cached))
                {
                    tools = cached;
                }
                else if (allowLiveDiscovery)
                {
                    try
                    {
                        var (ok, discovered, _) = await GetOrCreateMcpClient().DiscoverToolsAsync(plugin, ct).ConfigureAwait(false);
                        if (ok && discovered.Count > 0)
                        {
                            _discoveredToolsCache[plugin.Id] = discovered;
                            tools = discovered;
                        }
                    }
                    catch
                    {
                        // Jangan biarkan 1 plugin MCP bermasalah menggagalkan tool lain di bridge
                    }
                }
            }

            if (tools is null || tools.Count == 0)
            {
                continue;
            }

            foreach (var tool in tools)
            {
                if (string.IsNullOrWhiteSpace(tool.Name))
                {
                    continue;
                }

                var perm = ConnectorPolicyEvaluator.GetEffectivePermission(plugin, tool);
                if (!ConnectorPolicyEvaluator.ShouldExposeTool(perm))
                {
                    continue;
                }

                var fullName = AllocateUniqueToolName(usedNames, plugin, tool);
                result.Add(new ExposedCustomMcpTool(fullName, plugin, tool, perm));
            }
        }

        return result;
    }

    private static string AllocateUniqueToolName(HashSet<string> usedNames, McpPluginConfig plugin, McpToolDefinition tool)
    {
        var baseName = BuildMcpPluginToolName(plugin, tool);
        if (usedNames.Add(baseName))
        {
            return baseName;
        }

        var idSuffix = SanitizeToken(plugin.Id, "p");
        var withId = $"{baseName}_{idSuffix}";
        if (usedNames.Add(withId))
        {
            return withId;
        }

        var idx = 2;
        while (true)
        {
            var candidate = $"{withId}_{idx++}";
            if (usedNames.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static string SanitizeToken(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var chars = raw.Trim()
            .Select(c => char.IsLetterOrDigit(c) ? c : '_')
            .ToArray();
        var sanitized = new string(chars);
        return string.IsNullOrWhiteSpace(sanitized) ? fallback : sanitized;
    }

    private McpClientService GetOrCreateMcpClient()
    {
        if (_mcpClient is not null)
        {
            return _mcpClient;
        }

        lock (_mcpClientLock)
        {
            if (_mcpClient is null)
            {
                var log = new AppLogService(_store.Paths, _store.Redactor);
                _mcpClient = new McpClientService(_manager.HttpClient, log);
                _ownsMcpClient = true;
            }

            return _mcpClient;
        }
    }

    private void DisposeOwnedMcpClient()
    {
        lock (_mcpClientLock)
        {
            if (_ownsMcpClient && _mcpClient is not null)
            {
                try { _mcpClient.Dispose(); } catch { }
                _mcpClient = null;
                _ownsMcpClient = false;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DisposeOwnedMcpClient();
    }

    private static JsonObject BuildToolCallResult(JsonNode? idNode, bool isError, string output)
        => BuildResult(idNode, new JsonObject
        {
            ["isError"] = isError,
            ["content"] = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = output }
            }
        });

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
