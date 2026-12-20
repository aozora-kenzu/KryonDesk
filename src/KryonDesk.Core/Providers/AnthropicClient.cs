using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Providers;

// Client native Anthropic Messages API dengan dukungan streaming, thinking, dan tool_use
public sealed class AnthropicClient : IAiProviderClient
{
    private readonly HttpClient _http;

    public AnthropicClient(HttpClient http)
    {
        _http = http;
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamChatAsync(
        ProviderConfig provider,
        string apiKey,
        AiChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var baseUrl = NormalizeBaseUrl(provider.BaseUrl);
        var endpoint = $"{baseUrl}/v1/messages";
        var payload = BuildPayload(request);

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        ApplyHeaders(httpReq, provider, apiKey);

        HttpResponseMessage? resp = null;
        string? setupError = null;
        try
        {
            resp = await _http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(cancellationToken);
                setupError = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}: {(body.Length > 400 ? body[..400] + "..." : body)}";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            setupError = ex.Message;
        }

        if (setupError is not null || resp is null)
        {
            resp?.Dispose();
            yield return new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = setupError ?? "Request failed." };
            yield break;
        }

        using (resp)
        using (var stream = await resp.Content.ReadAsStreamAsync(cancellationToken))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            var usage = new TokenUsage();
            var activeTools = new Dictionary<int, (string Id, string Name, StringBuilder Json)>();
            string? currentEvent = null;

            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    currentEvent = line[6..].Trim();
                    continue;
                }

                if (!line.StartsWith("data:", StringComparison.Ordinal))
                {
                    continue;
                }

                var data = line[5..].Trim();
                foreach (var evt in ParseSseEvent(currentEvent, data, activeTools, usage))
                {
                    yield return evt;
                }
            }

            if (usage.TotalTokens > 0)
            {
                yield return new AiStreamEvent { Kind = AiStreamEventKind.Usage, Usage = usage };
            }

            yield return new AiStreamEvent { Kind = AiStreamEventKind.Completed };
        }
    }

    public async Task<List<ModelDescriptor>> FetchModelsAsync(
        ProviderConfig provider,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = NormalizeBaseUrl(provider.BaseUrl);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/models");
        ApplyHeaders(req, provider, apiKey);

        using var resp = await _http.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"Failed to fetch Anthropic models (HTTP {(int)resp.StatusCode}): {err}");
        }

        var json = await resp.Content.ReadAsStringAsync(cancellationToken);
        var root = JsonNode.Parse(json);
        var list = new List<ModelDescriptor>();
        if (root?["data"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                var id = item?["id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(id)) continue;
                var model = new ModelDescriptor
                {
                    Id = id,
                    DisplayName = item?["display_name"]?.GetValue<string>() ?? id,
                    ProviderId = provider.Id,
                    ProviderName = provider.Name,
                    ProviderKind = provider.Kind,
                    ContextWindow = 200_000,
                    SupportsTools = true
                };
                ModelEffortDetector.Apply(model);
                list.Add(model);
            }
        }
        return [.. list.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase)];
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(
        ProviderConfig provider,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var models = await FetchModelsAsync(provider, apiKey, cancellationToken);
            return (true, $"Connected ({models.Count} Claude models available).");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    internal static List<AiStreamEvent> ParseSseEvent(
        string? eventName,
        string dataJson,
        Dictionary<int, (string Id, string Name, StringBuilder Json)> activeTools,
        TokenUsage usage)
    {
        var events = new List<AiStreamEvent>();
        JsonNode? root;
        try { root = JsonNode.Parse(dataJson); }
        catch { return events; }
        if (root is null) return events;

        var type = root["type"]?.GetValue<string>() ?? eventName ?? string.Empty;
        switch (type)
        {
            case "message_start":
                usage.InputTokens = root["message"]?["usage"]?["input_tokens"]?.GetValue<int>() ?? usage.InputTokens;
                break;

            case "content_block_start":
                var block = root["content_block"];
                if (block?["type"]?.GetValue<string>() == "tool_use")
                {
                    var idx = root["index"]?.GetValue<int>() ?? 0;
                    var id = block["id"]?.GetValue<string>() ?? $"tool_{idx}";
                    var name = block["name"]?.GetValue<string>() ?? string.Empty;
                    activeTools[idx] = (id, name, new StringBuilder());
                }
                break;

            case "content_block_delta":
                var delta = root["delta"];
                var deltaType = delta?["type"]?.GetValue<string>();
                if (deltaType == "text_delta")
                {
                    var txt = delta?["text"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(txt))
                    {
                        events.Add(new AiStreamEvent { Kind = AiStreamEventKind.TextDelta, Text = txt });
                    }
                }
                else if (deltaType == "thinking_delta")
                {
                    var thought = delta?["thinking"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(thought))
                    {
                        events.Add(new AiStreamEvent { Kind = AiStreamEventKind.ReasoningDelta, Text = thought });
                    }
                }
                else if (deltaType == "input_json_delta")
                {
                    var idx = root["index"]?.GetValue<int>() ?? 0;
                    var partial = delta?["partial_json"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(partial) && activeTools.TryGetValue(idx, out var acc))
                    {
                        acc.Json.Append(partial);
                    }
                }
                break;

            case "content_block_stop":
                var stopIdx = root["index"]?.GetValue<int>() ?? 0;
                if (activeTools.Remove(stopIdx, out var completed))
                {
                    events.Add(new AiStreamEvent
                    {
                        Kind = AiStreamEventKind.ToolCallCompleted,
                        ToolCall = new AiToolCall
                        {
                            Id = completed.Id,
                            Name = completed.Name,
                            ArgumentsJson = completed.Json.Length == 0 ? "{}" : completed.Json.ToString()
                        }
                    });
                }
                break;

            case "message_delta":
                usage.OutputTokens = root["usage"]?["output_tokens"]?.GetValue<int>() ?? usage.OutputTokens;
                break;

            case "error":
                events.Add(new AiStreamEvent
                {
                    Kind = AiStreamEventKind.Error,
                    Text = root["error"]?["message"]?.GetValue<string>() ?? "Unknown Anthropic stream error."
                });
                break;
        }

        return events;
    }

    internal static JsonObject BuildPayload(AiChatRequest request)
    {
        var messages = new JsonArray();
        foreach (var msg in request.Messages)
        {
            if (msg.Role == "tool" && msg.ToolResult is not null)
            {
                messages.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "tool_result",
                            ["tool_use_id"] = msg.ToolResult.ToolCallId,
                            ["content"] = msg.ToolResult.Content,
                            ["is_error"] = msg.ToolResult.IsError
                        }
                    }
                });
            }
            else if (msg.Role == "assistant" && msg.ToolCalls.Count > 0)
            {
                var contentBlocks = new JsonArray();
                if (!string.IsNullOrEmpty(msg.Content))
                {
                    contentBlocks.Add(new JsonObject { ["type"] = "text", ["text"] = msg.Content });
                }
                foreach (var tc in msg.ToolCalls)
                {
                    JsonNode? inputNode;
                    try { inputNode = JsonNode.Parse(string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson); }
                    catch { inputNode = new JsonObject(); }

                    contentBlocks.Add(new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = tc.Id,
                        ["name"] = tc.Name,
                        ["input"] = inputNode
                    });
                }
                messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = contentBlocks });
            }
            else if (msg.Role == "user" && msg.Images.Count > 0)
            {
                var contentBlocks = new JsonArray();
                foreach (var img in msg.Images)
                {
                    contentBlocks.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["source"] = new JsonObject
                        {
                            ["type"] = "base64",
                            ["media_type"] = img.MimeType,
                            ["data"] = img.Base64Data
                        }
                    });
                }
                if (!string.IsNullOrEmpty(msg.Content))
                {
                    contentBlocks.Add(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = msg.Content
                    });
                }
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = contentBlocks });
            }
            else if (msg.Role is "user" or "assistant")
            {
                messages.Add(new JsonObject { ["role"] = msg.Role, ["content"] = msg.Content });
            }
        }

        var maxTokens = Math.Max(1024, request.MaxTokens);
        JsonObject? thinkingObj = null;
        if (request.ThinkingEffort != ThinkingEffort.Standard)
        {
            var budget = request.ThinkingEffort switch
            {
                ThinkingEffort.Low => 2048,
                ThinkingEffort.Medium => 8192,
                ThinkingEffort.High => 16384,
                ThinkingEffort.ExtraHigh => 32768,
                _ => 0
            };
            if (budget > 0)
            {
                thinkingObj = new JsonObject
                {
                    ["type"] = "enabled",
                    ["budget_tokens"] = budget
                };
                maxTokens = Math.Max(maxTokens, budget + 4096);
            }
        }

        var payload = new JsonObject
        {
            ["model"] = request.ModelId,
            ["max_tokens"] = maxTokens,
            ["stream"] = true,
            ["messages"] = messages
        };

        if (thinkingObj is not null)
        {
            payload["thinking"] = thinkingObj;
        }

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            payload["system"] = request.SystemPrompt;
        }

        if (request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var t in request.Tools)
            {
                JsonNode? schema;
                try { schema = JsonNode.Parse(t.InputSchemaJson); }
                catch { schema = JsonNode.Parse("{\"type\":\"object\",\"properties\":{}}"); }

                tools.Add(new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["input_schema"] = schema
                });
            }
            payload["tools"] = tools;
        }

        return payload;
    }

    private static void ApplyHeaders(HttpRequestMessage req, ProviderConfig provider, string apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.TryAddWithoutValidation("x-api-key", apiKey.Trim());
        }
        req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");

        foreach (var kv in provider.CustomHeaders)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            {
                req.Headers.TryAddWithoutValidation(kv.Key.Trim(), kv.Value.Trim());
            }
        }
    }

    private static string NormalizeBaseUrl(string url)
        => (string.IsNullOrWhiteSpace(url) ? "https://api.anthropic.com" : url.Trim()).TrimEnd('/');
}
