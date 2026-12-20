using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Providers;

// Client streaming untuk OpenAI, OpenRouter, GitHub Models (PAT), dan Custom OpenAI-compatible API
public sealed class OpenAiCompatibleClient : IAiProviderClient
{
    private readonly HttpClient _http;

    public OpenAiCompatibleClient(HttpClient http)
    {
        _http = http;
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamChatAsync(
        ProviderConfig provider,
        string apiKey,
        AiChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var endpoint = BuildChatEndpoint(provider);
        var payload = BuildChatPayload(request, provider.Kind);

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
                setupError = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}: {TruncateError(body)}";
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
            var toolAccumulators = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();
            TokenUsage? usage = null;

            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.Ordinal))
                {
                    continue;
                }

                var data = line[5..].Trim();
                if (data == "[DONE]")
                {
                    break;
                }

                foreach (var evt in ParseSseChunk(data, toolAccumulators, ref usage))
                {
                    yield return evt;
                }
            }

            foreach (var item in toolAccumulators.Values)
            {
                if (!string.IsNullOrWhiteSpace(item.Name))
                {
                    yield return new AiStreamEvent
                    {
                        Kind = AiStreamEventKind.ToolCallCompleted,
                        ToolCall = new AiToolCall
                        {
                            Id = string.IsNullOrWhiteSpace(item.Id) ? $"call_{Guid.NewGuid():N}"[..16] : item.Id,
                            Name = item.Name,
                            ArgumentsJson = item.Args.Length == 0 ? "{}" : item.Args.ToString()
                        }
                    };
                }
            }

            if (usage is not null)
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
        var url = provider.Kind == ProviderKind.GitHubModels
            ? "https://models.github.ai/catalog/models"
            : $"{baseUrl}/models";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyHeaders(req, provider, apiKey);

        using var resp = await _http.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"Failed to fetch models (HTTP {(int)resp.StatusCode}): {TruncateError(errBody)}");
        }

        var json = await resp.Content.ReadAsStringAsync(cancellationToken);
        return ParseModelsResponse(json, provider);
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(
        ProviderConfig provider,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var models = await FetchModelsAsync(provider, apiKey, cancellationToken);
            return (true, $"Connected ({models.Count} models available).");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    internal static List<AiStreamEvent> ParseSseChunk(
        string dataJson,
        SortedDictionary<int, (string Id, string Name, StringBuilder Args)> toolAccumulators,
        ref TokenUsage? usage)
    {
        var events = new List<AiStreamEvent>();
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(dataJson);
        }
        catch
        {
            return events;
        }

        if (root is null)
        {
            return events;
        }

        if (root["error"]?["message"]?.GetValue<string>() is { Length: > 0 } errMsg)
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = errMsg });
            return events;
        }

        if (root["usage"] is JsonObject usageObj)
        {
            var promptTokens = usageObj["prompt_tokens"]?.GetValue<int>() ?? 0;
            var completionTokens = usageObj["completion_tokens"]?.GetValue<int>() ?? 0;
            var reasoningTokens = usageObj["completion_tokens_details"]?["reasoning_tokens"]?.GetValue<int>() ?? 0;
            usage = new TokenUsage
            {
                InputTokens = promptTokens,
                OutputTokens = completionTokens,
                ReasoningTokens = reasoningTokens
            };
        }

        var choices = root["choices"]?.AsArray();
        if (choices is null || choices.Count == 0)
        {
            return events;
        }

        var delta = choices[0]?["delta"]?.AsObject();
        if (delta is null)
        {
            return events;
        }

        var reasoning = delta["reasoning_content"]?.GetValue<string>()
                        ?? delta["reasoning"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(reasoning))
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.ReasoningDelta, Text = reasoning });
        }

        var content = delta["content"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(content))
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.TextDelta, Text = content });
        }

        if (delta["tool_calls"] is JsonArray toolCalls)
        {
            foreach (var tc in toolCalls)
            {
                if (tc is null) continue;
                var idx = tc["index"]?.GetValue<int>() ?? 0;
                if (!toolAccumulators.TryGetValue(idx, out var acc))
                {
                    acc = (string.Empty, string.Empty, new StringBuilder());
                }

                var id = tc["id"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(id))
                {
                    acc.Id = id;
                }

                var fnName = tc["function"]?["name"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(fnName))
                {
                    acc.Name = string.IsNullOrEmpty(acc.Name) ? fnName : acc.Name + fnName;
                }

                var fnArgs = tc["function"]?["arguments"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(fnArgs))
                {
                    acc.Args.Append(fnArgs);
                }

                toolAccumulators[idx] = acc;
            }
        }

        return events;
    }

    internal static List<ModelDescriptor> ParseModelsResponse(string json, ProviderConfig provider)
    {
        var result = new List<ModelDescriptor>();
        var root = JsonNode.Parse(json);
        JsonArray? items = root as JsonArray ?? root?["data"]?.AsArray();
        if (items is null)
        {
            return result;
        }

        foreach (var item in items)
        {
            var id = item?["id"]?.GetValue<string>() ?? item?["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id)) continue;

            var display = item?["name"]?.GetValue<string>() ?? id;
            var ctx = item?["context_length"]?.GetValue<int>() ?? 128_000;
            var inPrice = 0.0;
            var outPrice = 0.0;

            if (item?["pricing"] is JsonObject pricing)
            {
                if (double.TryParse(pricing["prompt"]?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p))
                {
                    inPrice = p * 1_000_000.0;
                }
                if (double.TryParse(pricing["completion"]?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var c))
                {
                    outPrice = c * 1_000_000.0;
                }
            }

            var supportedParams = new List<string>();
            if (item?["supported_parameters"] is JsonArray paramsArr)
            {
                foreach (var pNode in paramsArr)
                {
                    var pStr = pNode?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(pStr)) supportedParams.Add(pStr);
                }
            }

            var model = new ModelDescriptor
            {
                Id = id,
                DisplayName = display,
                ProviderId = provider.Id,
                ProviderName = provider.Name,
                ProviderKind = provider.Kind,
                ContextWindow = ctx > 0 ? ctx : 128_000,
                SupportsTools = supportedParams.Count == 0 || supportedParams.Any(p => p.Equals("tools", StringComparison.OrdinalIgnoreCase)),
                InputPricePerMillion = inPrice,
                OutputPricePerMillion = outPrice,
                SupportedParameters = supportedParams
            };
            ModelEffortDetector.Apply(model);
            result.Add(model);
        }

        return [.. result.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase)];
    }

    private static string BuildChatEndpoint(ProviderConfig provider)
    {
        var baseUrl = NormalizeBaseUrl(provider.BaseUrl);
        return baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/chat/completions";
    }

    internal static JsonObject BuildChatPayload(AiChatRequest request, ProviderKind kind)
    {
        var messages = new JsonArray();

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new JsonObject
            {
                ["role"] = "system",
                ["content"] = request.SystemPrompt
            });
        }

        foreach (var msg in request.Messages)
        {
            if (msg.Role == "tool" && msg.ToolResult is not null)
            {
                messages.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = msg.ToolResult.ToolCallId,
                    ["content"] = msg.ToolResult.Content
                });
            }
            else if (msg.Role == "assistant" && msg.ToolCalls.Count > 0)
            {
                var calls = new JsonArray();
                foreach (var tc in msg.ToolCalls)
                {
                    calls.Add(new JsonObject
                    {
                        ["id"] = tc.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = tc.Name,
                            ["arguments"] = string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson
                        }
                    });
                }

                messages.Add(new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = string.IsNullOrEmpty(msg.Content) ? null : msg.Content,
                    ["tool_calls"] = calls
                });
            }
            else if (msg.Role == "user" && msg.Images.Count > 0)
            {
                var parts = new JsonArray();
                if (!string.IsNullOrEmpty(msg.Content))
                {
                    parts.Add(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = msg.Content
                    });
                }
                foreach (var img in msg.Images)
                {
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject
                        {
                            ["url"] = $"data:{img.MimeType};base64,{img.Base64Data}"
                        }
                    });
                }
                messages.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = parts
                });
            }
            else
            {
                messages.Add(new JsonObject
                {
                    ["role"] = msg.Role,
                    ["content"] = msg.Content
                });
            }
        }

        var payload = new JsonObject
        {
            ["model"] = request.ModelId,
            ["messages"] = messages,
            ["stream"] = true
        };

        if (kind is ProviderKind.OpenAI or ProviderKind.OpenRouter)
        {
            payload["stream_options"] = new JsonObject { ["include_usage"] = true };
        }

        if (request.ThinkingEffort != ThinkingEffort.Standard)
        {
            if (kind == ProviderKind.OpenRouter)
            {
                payload["reasoning"] = request.ThinkingEffort == ThinkingEffort.ExtraHigh
                    ? new JsonObject { ["max_tokens"] = 32000 }
                    : new JsonObject
                    {
                        ["effort"] = request.ThinkingEffort switch
                        {
                            ThinkingEffort.Low => "low",
                            ThinkingEffort.High => "high",
                            _ => "medium"
                        }
                    };
            }
            else
            {
                payload["reasoning_effort"] = request.ThinkingEffort switch
                {
                    ThinkingEffort.Low => "low",
                    ThinkingEffort.High or ThinkingEffort.ExtraHigh => "high",
                    _ => "medium"
                };
            }
        }

        if (request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var tool in request.Tools)
            {
                JsonNode? schema;
                try { schema = JsonNode.Parse(tool.InputSchemaJson); }
                catch { schema = JsonNode.Parse("{\"type\":\"object\",\"properties\":{}}"); }

                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = schema
                    }
                });
            }
            payload["tools"] = tools;
            payload["tool_choice"] = "auto";
        }

        return payload;
    }

    private static void ApplyHeaders(HttpRequestMessage req, ProviderConfig provider, string apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        }

        if (!string.IsNullOrWhiteSpace(provider.OrganizationId) && provider.Kind == ProviderKind.OpenAI)
        {
            req.Headers.TryAddWithoutValidation("OpenAI-Organization", provider.OrganizationId.Trim());
        }

        if (provider.Kind == ProviderKind.OpenRouter)
        {
            req.Headers.TryAddWithoutValidation("HTTP-Referer", "https://github.com/aozora-kenzu/KryonDesk");
            req.Headers.TryAddWithoutValidation("X-Title", "KryonDesk");
        }

        if (provider.Kind == ProviderKind.GitHubModels)
        {
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        }

        foreach (var kv in provider.CustomHeaders)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            {
                req.Headers.TryAddWithoutValidation(kv.Key.Trim(), kv.Value.Trim());
            }
        }
    }

    private static string NormalizeBaseUrl(string url)
        => (string.IsNullOrWhiteSpace(url) ? "https://api.openai.com/v1" : url.Trim()).TrimEnd('/');

    private static string TruncateError(string raw)
        => raw.Length <= 400 ? raw : raw[..400] + "...";
}
