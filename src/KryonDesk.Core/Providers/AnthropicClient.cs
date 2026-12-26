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
        // Opt-in retry hanya untuk penolakan pre-eksekusi (408/429/503); kegagalan transport tidak di-retry agar bebas double-billing
        httpReq.Options.Set(ResilientHttpHandler.AllowRetryKey, true);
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
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            setupError = FormatRequestException(ex);
        }

        if (setupError is not null || resp is null)
        {
            resp?.Dispose();
            yield return new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = setupError ?? "Request failed." };
            yield break;
        }

        using (resp)
        {
            // Cek Content-Type HTTP 200: jika application/json, baca & parse respons non-streaming atau error
            var mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (IsJsonContentType(mediaType))
            {
                string? jsonBody = null;
                string? bodyReadError = null;
                try
                {
                    jsonBody = await resp.Content.ReadAsStringAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    bodyReadError = FormatRequestException(ex);
                }

                if (bodyReadError is not null)
                {
                    yield return new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = bodyReadError };
                    yield break;
                }

                foreach (var evt in ParseNonStreamingJsonResponse(jsonBody ?? string.Empty))
                {
                    yield return evt;
                    if (evt.Kind == AiStreamEventKind.Error)
                    {
                        yield break;
                    }
                }
                yield break;
            }

            Stream? stream = null;
            string? streamOpenError = null;
            try
            {
                stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                streamOpenError = FormatRequestException(ex);
            }

            if (streamOpenError is not null || stream is null)
            {
                stream?.Dispose();
                yield return new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = streamOpenError ?? "Failed to open response stream." };
                yield break;
            }

            using (stream)
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                var usage = new TokenUsage();
                var activeTools = new Dictionary<int, (string Id, string Name, StringBuilder Json)>();
                var initialToolInputs = new Dictionary<int, string>();
                var dataBuffer = new StringBuilder();
                string? currentEvent = null;
                string? streamReadError = null;

                while (true)
                {
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        streamReadError = FormatRequestException(ex);
                        break;
                    }

                    if (line is null)
                    {
                        break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    // Framing SSE standar: dispatch pada baris kosong dan reset currentEvent pada setiap batas event
                    if (line.Length == 0)
                    {
                        var dispatchedEvent = currentEvent;
                        currentEvent = null;
                        if (dataBuffer.Length == 0)
                        {
                            continue;
                        }

                        var data = dataBuffer.ToString().Trim();
                        dataBuffer.Clear();
                        if (string.IsNullOrEmpty(data))
                        {
                            continue;
                        }

                        foreach (var evt in ParseSseEvent(dispatchedEvent, data, activeTools, usage, initialToolInputs))
                        {
                            yield return evt;
                            if (evt.Kind == AiStreamEventKind.Error)
                            {
                                yield break;
                            }
                        }
                        continue;
                    }

                    if (line.StartsWith(':'))
                    {
                        continue;
                    }

                    if (line.StartsWith("event:", StringComparison.Ordinal))
                    {
                        currentEvent = line[6..].Trim();
                        continue;
                    }

                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        var part = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
                        if (dataBuffer.Length > 0)
                        {
                            dataBuffer.Append('\n');
                        }
                        dataBuffer.Append(part);
                    }
                }

                if (streamReadError is not null)
                {
                    yield return new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = streamReadError };
                    yield break;
                }

                // Flush sisa buffer SSE jika EOF terjadi tanpa baris kosong penutup
                if (dataBuffer.Length > 0)
                {
                    var remaining = dataBuffer.ToString().Trim();
                    dataBuffer.Clear();
                    if (!string.IsNullOrEmpty(remaining))
                    {
                        foreach (var evt in ParseSseEvent(currentEvent, remaining, activeTools, usage, initialToolInputs))
                        {
                            yield return evt;
                            if (evt.Kind == AiStreamEventKind.Error)
                            {
                                yield break;
                            }
                        }
                    }
                }

                // Jika stream berakhir dengan tool call yang belum menerima content_block_stop, laporkan error (stream terpotong)
                if (activeTools.Count > 0)
                {
                    yield return new AiStreamEvent
                    {
                        Kind = AiStreamEventKind.Error,
                        Text = $"Anthropic stream ended prematurely with {activeTools.Count} incomplete tool call(s)."
                    };
                    yield break;
                }

                if (usage.TotalTokens > 0)
                {
                    yield return new AiStreamEvent { Kind = AiStreamEventKind.Usage, Usage = usage };
                }

                yield return new AiStreamEvent { Kind = AiStreamEventKind.Completed };
            }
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
        => ParseSseEvent(eventName, dataJson, activeTools, usage, initialToolInputs: null);

    internal static List<AiStreamEvent> ParseSseEvent(
        string? eventName,
        string dataJson,
        Dictionary<int, (string Id, string Name, StringBuilder Json)> activeTools,
        TokenUsage usage,
        Dictionary<int, string>? initialToolInputs)
    {
        var events = new List<AiStreamEvent>();
        JsonNode? root;
        try { root = JsonNode.Parse(dataJson); }
        catch { return events; }
        if (root is not JsonObject rootObj) return events;

        var type = TryGetString(rootObj["type"]) ?? eventName ?? string.Empty;
        switch (type)
        {
            case "message_start":
                var msgUsage = (rootObj["message"] as JsonObject)?["usage"] as JsonObject;
                if (msgUsage is not null && TryGetIntNullable(msgUsage["input_tokens"], out var inTokens))
                {
                    usage.InputTokens = inTokens;
                }
                break;

            case "content_block_start":
                if (rootObj["content_block"] is JsonObject block &&
                    string.Equals(TryGetString(block["type"]), "tool_use", StringComparison.Ordinal))
                {
                    var idx = TryGetInt(rootObj["index"]);
                    var id = TryGetString(block["id"]) ?? $"tool_{idx}";
                    var name = TryGetString(block["name"]) ?? string.Empty;
                    var sb = new StringBuilder();
                    // Simpan input awal non-kosong dari content_block_start sebagai fallback jika tidak ada input_json_delta
                    if (block["input"] is JsonObject inputObj && inputObj.Count > 0)
                    {
                        var initialJson = inputObj.ToJsonString();
                        if (initialToolInputs is not null)
                        {
                            initialToolInputs[idx] = initialJson;
                        }
                        else
                        {
                            sb.Append(initialJson);
                        }
                    }
                    else
                    {
                        initialToolInputs?.Remove(idx);
                    }
                    activeTools[idx] = (id, name, sb);
                }
                break;

            case "content_block_delta":
                if (rootObj["delta"] is JsonObject delta)
                {
                    var deltaType = TryGetString(delta["type"]);
                    if (deltaType == "text_delta")
                    {
                        var txt = TryGetString(delta["text"]);
                        if (!string.IsNullOrEmpty(txt))
                        {
                            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.TextDelta, Text = txt });
                        }
                    }
                    else if (deltaType == "thinking_delta")
                    {
                        var thought = TryGetString(delta["thinking"]);
                        if (!string.IsNullOrEmpty(thought))
                        {
                            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.ReasoningDelta, Text = thought });
                        }
                    }
                    else if (deltaType == "signature_delta")
                    {
                        var sig = TryGetString(delta["signature"]);
                        if (!string.IsNullOrEmpty(sig))
                        {
                            events.Add(new AiStreamEvent
                            {
                                Kind = AiStreamEventKind.ReasoningSignature,
                                Text = sig,
                                Signature = sig
                            });
                        }
                    }
                    else if (deltaType == "input_json_delta")
                    {
                        var idx = TryGetInt(rootObj["index"]);
                        var partial = TryGetString(delta["partial_json"]);
                        if (!string.IsNullOrEmpty(partial) && activeTools.TryGetValue(idx, out var acc))
                        {
                            acc.Json.Append(partial);
                        }
                    }
                }
                break;

            case "content_block_stop":
                var stopIdx = TryGetInt(rootObj["index"]);
                string? initialFallback = null;
                if (initialToolInputs is not null)
                {
                    initialToolInputs.Remove(stopIdx, out initialFallback);
                }

                if (activeTools.Remove(stopIdx, out var completed))
                {
                    var argsJson = completed.Json.Length > 0
                        ? completed.Json.ToString()
                        : (!string.IsNullOrWhiteSpace(initialFallback) ? initialFallback : "{}");
                    events.Add(new AiStreamEvent
                    {
                        Kind = AiStreamEventKind.ToolCallCompleted,
                        ToolCall = new AiToolCall
                        {
                            Id = completed.Id,
                            Name = completed.Name,
                            ArgumentsJson = argsJson
                        }
                    });
                }
                break;

            case "message_delta":
                if (rootObj["usage"] is JsonObject deltaUsage && TryGetIntNullable(deltaUsage["output_tokens"], out var outTokens))
                {
                    usage.OutputTokens = outTokens;
                }
                break;

            case "error":
                events.Add(new AiStreamEvent
                {
                    Kind = AiStreamEventKind.Error,
                    Text = ExtractErrorMessage(rootObj["error"]) ?? "Unknown Anthropic stream error."
                });
                break;
        }

        return events;
    }

    internal static List<AiStreamEvent> ParseNonStreamingJsonResponse(string jsonBody)
    {
        var events = new List<AiStreamEvent>();
        if (string.IsNullOrWhiteSpace(jsonBody))
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = "Empty JSON response from Anthropic." });
            return events;
        }

        JsonNode? root;
        try { root = JsonNode.Parse(jsonBody); }
        catch (Exception ex)
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = $"Invalid JSON response from Anthropic: {ex.Message}" });
            return events;
        }

        if (root is not JsonObject rootObj)
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = $"Unexpected JSON response: {(jsonBody.Length > 400 ? jsonBody[..400] + "..." : jsonBody)}" });
            return events;
        }

        if (string.Equals(TryGetString(rootObj["type"]), "error", StringComparison.OrdinalIgnoreCase) ||
            rootObj["error"] is not null)
        {
            events.Add(new AiStreamEvent
            {
                Kind = AiStreamEventKind.Error,
                Text = ExtractErrorMessage(rootObj["error"]) ?? "Anthropic returned an error response."
            });
            return events;
        }

        if (rootObj["content"] is not JsonArray contentArr)
        {
            events.Add(new AiStreamEvent
            {
                Kind = AiStreamEventKind.Error,
                Text = $"Unexpected JSON response instead of SSE stream: {(jsonBody.Length > 400 ? jsonBody[..400] + "..." : jsonBody)}"
            });
            return events;
        }

        foreach (var item in contentArr)
        {
            if (item is not JsonObject block) continue;
            var bType = TryGetString(block["type"]);
            if (bType == "thinking")
            {
                var thought = TryGetString(block["thinking"]);
                if (!string.IsNullOrEmpty(thought))
                {
                    events.Add(new AiStreamEvent { Kind = AiStreamEventKind.ReasoningDelta, Text = thought });
                }
                var sig = TryGetString(block["signature"]);
                if (!string.IsNullOrEmpty(sig))
                {
                    events.Add(new AiStreamEvent { Kind = AiStreamEventKind.ReasoningSignature, Text = sig, Signature = sig });
                }
            }
            else if (bType == "text")
            {
                var txt = TryGetString(block["text"]);
                if (!string.IsNullOrEmpty(txt))
                {
                    events.Add(new AiStreamEvent { Kind = AiStreamEventKind.TextDelta, Text = txt });
                }
            }
            else if (bType == "tool_use")
            {
                var name = TryGetString(block["name"]);
                if (string.IsNullOrWhiteSpace(name)) continue;
                var id = TryGetString(block["id"]) ?? $"tool_{Guid.NewGuid():N}"[..14];
                events.Add(new AiStreamEvent
                {
                    Kind = AiStreamEventKind.ToolCallCompleted,
                    ToolCall = new AiToolCall
                    {
                        Id = id,
                        Name = name,
                        ArgumentsJson = block["input"]?.ToJsonString() ?? "{}"
                    }
                });
            }
        }

        if (rootObj["usage"] is JsonObject uObj)
        {
            var usage = new TokenUsage
            {
                InputTokens = TryGetInt(uObj["input_tokens"]),
                OutputTokens = TryGetInt(uObj["output_tokens"])
            };
            if (usage.TotalTokens > 0)
            {
                events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Usage, Usage = usage });
            }
        }

        events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Completed });
        return events;
    }

    private static string? ExtractErrorMessage(JsonNode? errNode)
    {
        if (errNode is null) return null;
        if (errNode is JsonValue val && val.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
        {
            return s;
        }
        if (errNode is JsonObject errObj)
        {
            return TryGetString(errObj["message"]) ?? errObj.ToJsonString();
        }
        return errNode.ToJsonString();
    }

    private static string? TryGetString(JsonNode? node)
        => node is JsonValue val && val.TryGetValue<string>(out var s) ? s : null;

    private static int TryGetInt(JsonNode? node)
        => TryGetIntNullable(node, out var value) ? value : 0;

    private static bool TryGetIntNullable(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue val) return false;
        if (val.TryGetValue<int>(out var i))
        {
            value = i;
            return true;
        }
        if (val.TryGetValue<long>(out var l))
        {
            value = (int)Math.Clamp(l, int.MinValue, int.MaxValue);
            return true;
        }
        if (val.TryGetValue<double>(out var d) && double.IsFinite(d))
        {
            value = (int)Math.Clamp(Math.Round(d), int.MinValue, int.MaxValue);
            return true;
        }
        return false;
    }

    private static bool IsJsonContentType(string? mediaType)
        => string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
           || (mediaType is not null && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    private static string FormatRequestException(Exception ex)
        => ex is OperationCanceledException
            ? "Request timed out while waiting for Anthropic."
            : ex.Message;

    internal static JsonObject BuildPayload(AiChatRequest request)
    {
        var messages = new JsonArray();
        for (var i = 0; i < request.Messages.Count; i++)
        {
            var msg = request.Messages[i];
            if (msg.Role == "tool" && msg.ToolResult is not null)
            {
                // Gabungkan semua tool_result berturut-turut ke satu pesan role=user (menghindari HTTP 400 parallel tool calls)
                var toolBlocks = new JsonArray();
                while (i < request.Messages.Count &&
                       request.Messages[i].Role == "tool" &&
                       request.Messages[i].ToolResult is { } tr)
                {
                    toolBlocks.Add(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = tr.ToolCallId,
                        ["content"] = tr.Content,
                        ["is_error"] = tr.IsError
                    });
                    i++;
                }
                i--; // Compensate outer for-loop increment

                messages.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = toolBlocks
                });
            }
            else if (msg.Role == "assistant" &&
                     (msg.ToolCalls.Count > 0 ||
                      (!string.IsNullOrEmpty(msg.ThinkingContent) && !string.IsNullOrEmpty(msg.ThinkingSignature))))
            {
                var contentBlocks = new JsonArray();
                // Sisipkan thinking block + signature di awal pesan assistant agar Anthropic Extended Thinking multi-turn valid
                if (!string.IsNullOrEmpty(msg.ThinkingContent) && !string.IsNullOrEmpty(msg.ThinkingSignature))
                {
                    contentBlocks.Add(new JsonObject
                    {
                        ["type"] = "thinking",
                        ["thinking"] = msg.ThinkingContent,
                        ["signature"] = msg.ThinkingSignature
                    });
                }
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
                ThinkingEffort.ExtraHigh or ThinkingEffort.Max => 32768,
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
                var headerName = kv.Key.Trim();
                // Hapus header lama agar custom header tidak terduplikasi dengan header bawaan
                req.Headers.Remove(headerName);
                req.Headers.TryAddWithoutValidation(headerName, kv.Value.Trim());
            }
        }
    }

    private static string NormalizeBaseUrl(string url)
    {
        var normalized = (string.IsNullOrWhiteSpace(url) ? "https://api.anthropic.com" : url.Trim()).TrimEnd('/');
        // Normalisasi suffix /v1 agar custom BaseUrl tidak membentuk path ganda /v1/v1/messages
        while (normalized.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^3].TrimEnd('/');
        }
        return string.IsNullOrWhiteSpace(normalized) ? "https://api.anthropic.com" : normalized;
    }
}
