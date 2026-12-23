using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.Core.Mcp;

// Client JSON-RPC 2.0 MCP (Stdio & HTTP) untuk discovery dan pemanggilan plugin tools
public sealed class McpClientService
{
    private readonly HttpClient _http;
    private readonly AppLogService _log;

    public McpClientService(HttpClient http, AppLogService log)
    {
        _http = http;
        _log = log;
    }

    public async Task<(bool Success, List<McpToolDefinition> Tools, string Status)> DiscoverToolsAsync(
        McpPluginConfig plugin,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (plugin.Transport == McpTransport.Http)
            {
                return await DiscoverHttpAsync(plugin, cancellationToken);
            }
            return await DiscoverStdioAsync(plugin, cancellationToken);
        }
        catch (Exception ex)
        {
            _log.Warn("MCP", $"Plugin '{plugin.Name}' discovery failed: {ex.Message}");
            return (false, [], ex.Message);
        }
    }

    public async Task<(bool IsError, string Output)> CallToolAsync(
        McpPluginConfig plugin,
        string toolName,
        string argumentsJson,
        CancellationToken cancellationToken = default)
    {
        try
        {
            JsonNode? argsNode;
            try { argsNode = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson); }
            catch { argsNode = new JsonObject(); }

            var callReq = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = toolName,
                    ["arguments"] = argsNode
                }
            };

            if (plugin.Transport == McpTransport.Http)
            {
                var respNode = await PostHttpJsonRpcAsync(plugin.EndpointUrl, callReq, cancellationToken);
                return ExtractToolCallResult(respNode);
            }

            using var proc = StartStdioProcess(plugin);
            try
            {
                await SendInitializeAsync(proc, cancellationToken);
                await proc.StandardInput.WriteLineAsync(callReq.ToJsonString());
                await proc.StandardInput.FlushAsync(cancellationToken);

                var respLine = await ReadJsonResponseAsync(proc.StandardOutput, 2, cancellationToken);
                if (respLine is null) return (true, "MCP server closed without returning tool result.");
                return ExtractToolCallResult(JsonNode.Parse(respLine));
            }
            finally
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch (Exception ex)
        {
            return (true, $"MCP error: {ex.Message}");
        }
    }

    private async Task<(bool, List<McpToolDefinition>, string)> DiscoverStdioAsync(McpPluginConfig plugin, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(plugin.Command))
        {
            return (false, [], "Command is required for Stdio transport.");
        }

        using var proc = StartStdioProcess(plugin);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

            await SendInitializeAsync(proc, timeoutCts.Token);

            var listReq = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/list",
                ["params"] = new JsonObject()
            };
            await proc.StandardInput.WriteLineAsync(listReq.ToJsonString());
            await proc.StandardInput.FlushAsync(timeoutCts.Token);

            var line = await ReadJsonResponseAsync(proc.StandardOutput, 2, timeoutCts.Token);
            if (line is null)
            {
                return (false, [], "No tools/list response received from MCP server.");
            }

            var tools = ParseToolsList(JsonNode.Parse(line));
            return (true, tools, $"Connected ({tools.Count} tools)");
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    private async Task<(bool, List<McpToolDefinition>, string)> DiscoverHttpAsync(McpPluginConfig plugin, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(plugin.EndpointUrl))
        {
            return (false, [], "Endpoint URL is required for HTTP transport.");
        }

        var listReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/list",
            ["params"] = new JsonObject()
        };
        var respNode = await PostHttpJsonRpcAsync(plugin.EndpointUrl, listReq, ct);
        var tools = ParseToolsList(respNode);
        return (true, tools, $"Connected ({tools.Count} tools)");
    }

    private async Task<JsonNode?> PostHttpJsonRpcAsync(string url, JsonObject payload, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct);
        return JsonNode.Parse(body);
    }

    private Process StartStdioProcess(McpPluginConfig plugin)
    {
        var psi = new ProcessStartInfo(plugin.Command, plugin.Arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var kv in plugin.EnvironmentVariables)
        {
            psi.Environment[kv.Key] = kv.Value;
        }

        var proc = new Process { StartInfo = psi };
        // Kuras stderr secara asinkron agar pipe OS tidak penuh dan menyebabkan deadlock JSON-RPC
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                _log.Warn("MCP", $"[{plugin.Name}] {e.Data}");
            }
        };
        proc.Start();
        proc.BeginErrorReadLine();
        return proc;
    }

    private static async Task SendInitializeAsync(Process proc, CancellationToken ct)
    {
        var init = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "KryonDesk", ["version"] = GitHubUpdateService.CurrentVersion }
            }
        };
        await proc.StandardInput.WriteLineAsync(init.ToJsonString());
        await proc.StandardInput.FlushAsync(ct);
        await ReadJsonResponseAsync(proc.StandardOutput, 1, ct);

        var notify = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" };
        await proc.StandardInput.WriteLineAsync(notify.ToJsonString());
        await proc.StandardInput.FlushAsync(ct);
    }

    private static async Task<string?> ReadJsonResponseAsync(StreamReader reader, int expectedId, CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{'))
            {
                continue;
            }
            try
            {
                var node = JsonNode.Parse(line);
                if (node?["id"]?.GetValue<int>() == expectedId)
                {
                    return line;
                }
            }
            catch { /* abaikan baris bukan JSON-RPC */ }
        }
        return null;
    }

    private static List<McpToolDefinition> ParseToolsList(JsonNode? node)
    {
        var list = new List<McpToolDefinition>();
        var arr = node?["result"]?["tools"]?.AsArray();
        if (arr is null) return list;

        foreach (var item in arr)
        {
            var name = item?["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name)) continue;
            var annotations = item?["annotations"];
            bool? readOnlyHint = annotations?["readOnlyHint"] is JsonNode ro && ro.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
                ? ro.GetValue<bool>()
                : null;
            bool? destructiveHint = annotations?["destructiveHint"] is JsonNode dest && dest.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
                ? dest.GetValue<bool>()
                : null;
            list.Add(new McpToolDefinition
            {
                Name = name,
                Description = item?["description"]?.GetValue<string>() ?? string.Empty,
                InputSchemaJson = item?["inputSchema"]?.ToJsonString() ?? "{\"type\":\"object\",\"properties\":{}}",
                ReadOnlyHint = readOnlyHint,
                DestructiveHint = destructiveHint
            });
        }
        return list;
    }

    private static (bool IsError, string Output) ExtractToolCallResult(JsonNode? node)
    {
        if (node?["error"] is JsonObject err)
        {
            return (true, err["message"]?.GetValue<string>() ?? "MCP tool error");
        }

        var isError = node?["result"]?["isError"]?.GetValue<bool>() == true;
        var content = node?["result"]?["content"]?.AsArray();
        if (content is not null)
        {
            var sb = new StringBuilder();
            foreach (var item in content)
            {
                var text = item?["text"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(text)) sb.AppendLine(text);
            }
            return (isError, sb.ToString().Trim());
        }

        return (isError, node?["result"]?.ToJsonString() ?? string.Empty);
    }
}
