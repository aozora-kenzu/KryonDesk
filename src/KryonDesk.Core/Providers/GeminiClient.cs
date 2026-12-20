using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Providers;

// Client native Google Gemini API dengan dukungan streaming SSE, thought parts, dan functionCall
public sealed class GeminiClient : IAiProviderClient
{
    private readonly HttpClient _http;

    public GeminiClient(HttpClient http)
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
        var model = request.ModelId.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? request.ModelId[7..]
            : request.ModelId;
        var endpoint = $"{baseUrl}/v1beta/models/{Uri.EscapeDataString(model)}:streamGenerateContent?alt=sse";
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
            TokenUsage? usage = null;
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.Ordinal))
                {
                    continue;
                }

                var data = line[5..].Trim();
                foreach (var evt in ParseSseChunk(data, ref usage))
                {
                    yield return evt;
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
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1beta/models");
        ApplyHeaders(req, provider, apiKey);

        using var resp = await _http.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"Failed to fetch Gemini models (HTTP {(int)resp.StatusCode}): {err}");
        }

        var json = await resp.Content.ReadAsStringAsync(cancellationToken);
        var root = JsonNode.Parse(json);
        var list = new List<ModelDescriptor>();
        if (root?["models"] is JsonArray models)
        {
            foreach (var item in models)
            {
                var methods = item?["supportedGenerationMethods"]?.AsArray();
                var supportsGenerate = methods?.Any(m => m?.GetValue<string>() == "generateContent") == true;
                if (!supportsGenerate) continue;

                var fullName = item?["name"]?.GetValue<string>() ?? string.Empty;
                var id = fullName.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? fullName[7..] : fullName;
                if (string.IsNullOrWhiteSpace(id)) continue;

                var model = new ModelDescriptor
                {
                    Id = id,
                    DisplayName = item?["displayName"]?.GetValue<string>() ?? id,
                    ProviderId = provider.Id,
                    ProviderName = provider.Name,
                    ProviderKind = provider.Kind,
                    ContextWindow = item?["inputTokenLimit"]?.GetValue<int>() ?? 1_048_576,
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
            return (true, $"Connected ({models.Count} Gemini models available).");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    internal static List<AiStreamEvent> ParseSseChunk(string dataJson, ref TokenUsage? usage)
    {
        var events = new List<AiStreamEvent>();
        JsonNode? root;
        try { root = JsonNode.Parse(dataJson); }
        catch { return events; }
        if (root is null) return events;

        if (root["error"]?["message"]?.GetValue<string>() is { Length: > 0 } errMsg)
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = errMsg });
            return events;
        }

        if (root["usageMetadata"] is JsonObject um)
        {
            usage = new TokenUsage
            {
                InputTokens = um["promptTokenCount"]?.GetValue<int>() ?? 0,
                OutputTokens = um["candidatesTokenCount"]?.GetValue<int>() ?? 0,
                ReasoningTokens = um["thoughtsTokenCount"]?.GetValue<int>() ?? 0
            };
        }

        var parts = root["candidates"]?[0]?["content"]?["parts"]?.AsArray();
        if (parts is null) return events;

        foreach (var part in parts)
        {
            if (part is null) continue;
            var isThought = part["thought"]?.GetValue<bool>() == true;
            var text = part["text"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(text))
            {
                events.Add(new AiStreamEvent
                {
                    Kind = isThought ? AiStreamEventKind.ReasoningDelta : AiStreamEventKind.TextDelta,
                    Text = text
                });
            }

            if (part["functionCall"] is JsonObject fc)
            {
                var name = fc["name"]?.GetValue<string>() ?? string.Empty;
                var argsJson = fc["args"]?.ToJsonString() ?? "{}";
                if (!string.IsNullOrWhiteSpace(name))
                {
                    events.Add(new AiStreamEvent
                    {
                        Kind = AiStreamEventKind.ToolCallCompleted,
                        ToolCall = new AiToolCall
                        {
                            Id = $"gem_{Guid.NewGuid():N}"[..14],
                            Name = name,
                            ArgumentsJson = argsJson
                        }
                    });
                }
            }
        }

        return events;
    }

    internal static JsonObject BuildPayload(AiChatRequest request)
    {
        var contents = new JsonArray();
        foreach (var msg in request.Messages)
        {
            if (msg.Role == "tool" && msg.ToolResult is not null)
            {
                contents.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["functionResponse"] = new JsonObject
                            {
                                ["name"] = msg.ToolResult.ToolName,
                                ["response"] = new JsonObject
                                {
                                    ["result"] = msg.ToolResult.Content
                                }
                            }
                        }
                    }
                });
            }
            else if (msg.Role == "assistant" && msg.ToolCalls.Count > 0)
            {
                var parts = new JsonArray();
                if (!string.IsNullOrEmpty(msg.Content))
                {
                    parts.Add(new JsonObject { ["text"] = msg.Content });
                }
                foreach (var tc in msg.ToolCalls)
                {
                    JsonNode? argsNode;
                    try { argsNode = JsonNode.Parse(string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson); }
                    catch { argsNode = new JsonObject(); }

                    parts.Add(new JsonObject
                    {
                        ["functionCall"] = new JsonObject
                        {
                            ["name"] = tc.Name,
                            ["args"] = argsNode
                        }
                    });
                }
                contents.Add(new JsonObject { ["role"] = "model", ["parts"] = parts });
            }
            else if (msg.Role == "user" && msg.Images.Count > 0)
            {
                var parts = new JsonArray();
                foreach (var img in msg.Images)
                {
                    parts.Add(new JsonObject
                    {
                        ["inlineData"] = new JsonObject
                        {
                            ["mimeType"] = img.MimeType,
                            ["data"] = img.Base64Data
                        }
                    });
                }
                if (!string.IsNullOrEmpty(msg.Content))
                {
                    parts.Add(new JsonObject { ["text"] = msg.Content });
                }
                contents.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = parts
                });
            }
            else if (msg.Role is "user" or "assistant")
            {
                contents.Add(new JsonObject
                {
                    ["role"] = msg.Role == "assistant" ? "model" : "user",
                    ["parts"] = new JsonArray { new JsonObject { ["text"] = msg.Content } }
                });
            }
        }

        var genConfig = new JsonObject
        {
            ["maxOutputTokens"] = Math.Max(1024, request.MaxTokens),
            ["temperature"] = request.Temperature
        };

        if (request.ThinkingEffort != ThinkingEffort.Standard)
        {
            var budget = request.ThinkingEffort switch
            {
                ThinkingEffort.Low => 2048,
                ThinkingEffort.Medium => 8192,
                ThinkingEffort.High => 16384,
                ThinkingEffort.ExtraHigh => 24576,
                _ => 0
            };
            if (budget > 0)
            {
                genConfig["thinkingConfig"] = new JsonObject
                {
                    ["thinkingBudget"] = budget,
                    ["includeThoughts"] = true
                };
            }
        }

        var payload = new JsonObject
        {
            ["contents"] = contents,
            ["generationConfig"] = genConfig
        };

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            payload["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray { new JsonObject { ["text"] = request.SystemPrompt } }
            };
        }

        if (request.Tools.Count > 0)
        {
            var decls = new JsonArray();
            foreach (var t in request.Tools)
            {
                JsonNode? schema;
                try { schema = JsonNode.Parse(t.InputSchemaJson); }
                catch { schema = JsonNode.Parse("{\"type\":\"object\",\"properties\":{}}"); }

                decls.Add(new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = schema
                });
            }
            payload["tools"] = new JsonArray
            {
                new JsonObject { ["functionDeclarations"] = decls }
            };
        }

        return payload;
    }

    private static void ApplyHeaders(HttpRequestMessage req, ProviderConfig provider, string apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey.Trim());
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
        => (string.IsNullOrWhiteSpace(url) ? "https://generativelanguage.googleapis.com" : url.Trim()).TrimEnd('/');
}
