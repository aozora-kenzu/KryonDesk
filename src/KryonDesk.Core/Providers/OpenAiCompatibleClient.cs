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
                setupError = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}: {TruncateError(body)}";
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
            // Cek Content-Type HTTP 200: jika application/json (bukan text/event-stream), baca & parse respons non-streaming atau error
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
                var toolAccumulators = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();
                TokenUsage? usage = null;
                var dataBuffer = new StringBuilder();
                string? streamReadError = null;
                var hitDone = false;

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

                    // Framing SSE standar: baris kosong men-dispatch akumulasi multi-line data:
                    if (line.Length == 0)
                    {
                        if (dataBuffer.Length == 0)
                        {
                            continue;
                        }

                        var data = dataBuffer.ToString().Trim();
                        dataBuffer.Clear();

                        if (data == "[DONE]")
                        {
                            hitDone = true;
                            break;
                        }

                        foreach (var evt in ParseSseChunk(data, toolAccumulators, ref usage))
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

                // Flush sisa buffer SSE jika stream berakhir tanpa baris kosong penutup
                if (!hitDone && dataBuffer.Length > 0)
                {
                    var remaining = dataBuffer.ToString().Trim();
                    dataBuffer.Clear();
                    if (!string.IsNullOrEmpty(remaining) && remaining != "[DONE]")
                    {
                        foreach (var evt in ParseSseChunk(remaining, toolAccumulators, ref usage))
                        {
                            yield return evt;
                            if (evt.Kind == AiStreamEventKind.Error)
                            {
                                yield break;
                            }
                        }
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
        ApplyHeaders(req, provider, apiKey, includeGitHubAccept: true);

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

        if (root is not JsonObject rootObj)
        {
            return events;
        }

        var errMsg = ExtractErrorMessage(rootObj["error"]);
        if (!string.IsNullOrEmpty(errMsg))
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = errMsg });
            return events;
        }

        if (rootObj["usage"] is JsonObject usageObj)
        {
            var promptTokens = TryGetInt(usageObj["prompt_tokens"]);
            var completionTokens = TryGetInt(usageObj["completion_tokens"]);
            var detailsObj = usageObj["completion_tokens_details"] as JsonObject;
            var reasoningTokens = TryGetInt(detailsObj?["reasoning_tokens"]);
            usage = new TokenUsage
            {
                InputTokens = promptTokens,
                OutputTokens = completionTokens,
                ReasoningTokens = reasoningTokens
            };
        }

        if (rootObj["choices"] is not JsonArray { Count: > 0 } choices || choices[0] is not JsonObject firstChoice)
        {
            return events;
        }

        if (firstChoice["delta"] is not JsonObject delta)
        {
            return events;
        }

        var reasoning = TryGetText(delta["reasoning_content"])
                        ?? TryGetText(delta["reasoning"])
                        ?? TryGetText(delta["reasoning_details"]);
        if (!string.IsNullOrEmpty(reasoning))
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.ReasoningDelta, Text = reasoning });
        }

        var content = TryGetText(delta["content"]);
        if (!string.IsNullOrEmpty(content))
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.TextDelta, Text = content });
        }

        if (delta["tool_calls"] is JsonArray toolCalls)
        {
            foreach (var tc in toolCalls)
            {
                if (tc is not JsonObject tcObj) continue;

                var id = TryGetString(tcObj["id"]);
                int idx;
                if (TryGetIntNullable(tcObj["index"], out var parsedIdx))
                {
                    idx = parsedIdx;
                }
                else if (!string.IsNullOrEmpty(id))
                {
                    // Jika field "index" tidak ada, cocokkan dengan akumulator ber-id sama; jika id baru berbeda dari index 0 yang sudah terisi, alokasikan indeks baru
                    var matchedIdx = -1;
                    foreach (var kv in toolAccumulators)
                    {
                        if (string.Equals(kv.Value.Id, id, StringComparison.Ordinal))
                        {
                            matchedIdx = kv.Key;
                            break;
                        }
                    }

                    if (matchedIdx >= 0)
                    {
                        idx = matchedIdx;
                    }
                    else if (toolAccumulators.TryGetValue(0, out var zeroAcc) && !string.IsNullOrEmpty(zeroAcc.Id))
                    {
                        idx = toolAccumulators.Keys.Max() + 1;
                    }
                    else
                    {
                        idx = 0;
                    }
                }
                else
                {
                    idx = toolAccumulators.Count > 0 ? toolAccumulators.Keys.Max() : 0;
                }

                if (!toolAccumulators.TryGetValue(idx, out var acc))
                {
                    acc = (string.Empty, string.Empty, new StringBuilder());
                }

                if (!string.IsNullOrEmpty(id))
                {
                    acc.Id = id;
                }

                var fnObj = tcObj["function"] as JsonObject;
                var fnName = TryGetString(fnObj?["name"]);
                if (!string.IsNullOrEmpty(fnName))
                {
                    // Hindari duplikasi nama fungsi bila provider mengirim nama lengkap berulang pada tiap delta
                    if (string.IsNullOrEmpty(acc.Name))
                    {
                        acc.Name = fnName;
                    }
                    else if (!string.Equals(acc.Name, fnName, StringComparison.Ordinal))
                    {
                        acc.Name += fnName;
                    }
                }

                var fnArgs = TryGetString(fnObj?["arguments"]);
                if (!string.IsNullOrEmpty(fnArgs))
                {
                    acc.Args.Append(fnArgs);
                }

                toolAccumulators[idx] = acc;
            }
        }

        return events;
    }

    internal static List<AiStreamEvent> ParseNonStreamingJsonResponse(string jsonBody)
    {
        var events = new List<AiStreamEvent>();
        if (string.IsNullOrWhiteSpace(jsonBody))
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = "Empty JSON response from provider." });
            return events;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(jsonBody);
        }
        catch (Exception ex)
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = $"Invalid JSON response from provider: {ex.Message}" });
            return events;
        }

        if (root is not JsonObject rootObj)
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = $"Unexpected JSON response: {TruncateError(jsonBody)}" });
            return events;
        }

        var errMsg = ExtractErrorMessage(rootObj["error"]);
        if (!string.IsNullOrEmpty(errMsg))
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = errMsg });
            return events;
        }

        if (rootObj["choices"] is not JsonArray { Count: > 0 } choices || choices[0] is not JsonObject firstChoice)
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = $"Unexpected JSON response instead of SSE stream: {TruncateError(jsonBody)}" });
            return events;
        }

        var msgObj = firstChoice["message"] as JsonObject ?? firstChoice["delta"] as JsonObject;
        if (msgObj is not null)
        {
            var reasoning = TryGetText(msgObj["reasoning_content"])
                            ?? TryGetText(msgObj["reasoning"])
                            ?? TryGetText(msgObj["reasoning_details"]);
            if (!string.IsNullOrEmpty(reasoning))
            {
                events.Add(new AiStreamEvent { Kind = AiStreamEventKind.ReasoningDelta, Text = reasoning });
            }

            var content = TryGetText(msgObj["content"]);
            if (!string.IsNullOrEmpty(content))
            {
                events.Add(new AiStreamEvent { Kind = AiStreamEventKind.TextDelta, Text = content });
            }

            if (msgObj["tool_calls"] is JsonArray toolCalls)
            {
                foreach (var tc in toolCalls)
                {
                    if (tc is not JsonObject tcObj) continue;
                    var fnObj = tcObj["function"] as JsonObject;
                    var fnName = TryGetString(fnObj?["name"]);
                    if (string.IsNullOrWhiteSpace(fnName)) continue;
                    var tcId = TryGetString(tcObj["id"]);
                    var fnArgs = TryGetString(fnObj?["arguments"]);
                    events.Add(new AiStreamEvent
                    {
                        Kind = AiStreamEventKind.ToolCallCompleted,
                        ToolCall = new AiToolCall
                        {
                            Id = string.IsNullOrWhiteSpace(tcId) ? $"call_{Guid.NewGuid():N}"[..16] : tcId,
                            Name = fnName,
                            ArgumentsJson = string.IsNullOrWhiteSpace(fnArgs) ? "{}" : fnArgs
                        }
                    });
                }
            }
        }

        if (rootObj["usage"] is JsonObject usageObj)
        {
            var detailsObj = usageObj["completion_tokens_details"] as JsonObject;
            events.Add(new AiStreamEvent
            {
                Kind = AiStreamEventKind.Usage,
                Usage = new TokenUsage
                {
                    InputTokens = TryGetInt(usageObj["prompt_tokens"]),
                    OutputTokens = TryGetInt(usageObj["completion_tokens"]),
                    ReasoningTokens = TryGetInt(detailsObj?["reasoning_tokens"])
                }
            });
        }

        events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Completed });
        return events;
    }

    private static string? ExtractErrorMessage(JsonNode? errNode)
    {
        if (errNode is null) return null;
        if (errNode is JsonValue val)
        {
            return val.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
        }
        if (errNode is JsonObject errObj)
        {
            return TryGetString(errObj["message"])
                   ?? TryGetString(errObj["error"])
                   ?? errObj.ToJsonString();
        }
        return errNode.ToJsonString();
    }

    private static string? TryGetString(JsonNode? node)
    {
        if (node is JsonValue val && val.TryGetValue<string>(out var s))
        {
            return s;
        }
        return null;
    }

    private static string? TryGetText(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue val)
        {
            return val.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s) ? s : null;
        }
        if (node is JsonObject obj)
        {
            return TryGetText(obj["text"])
                   ?? TryGetText(obj["content"])
                   ?? TryGetText(obj["thinking"])
                   ?? TryGetText(obj["summary"])
                   ?? TryGetText(obj["reasoning"])
                   ?? TryGetText(obj["value"]);
        }
        if (node is JsonArray arr)
        {
            var sb = new StringBuilder();
            foreach (var item in arr)
            {
                var part = TryGetText(item);
                if (!string.IsNullOrEmpty(part))
                {
                    sb.Append(part);
                }
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }
        return null;
    }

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
            ? "Request timed out while waiting for the provider."
            : ex.Message;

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
                payload["reasoning"] = request.ThinkingEffort is ThinkingEffort.ExtraHigh or ThinkingEffort.Max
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
                    ThinkingEffort.High or ThinkingEffort.ExtraHigh or ThinkingEffort.Max => "high",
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

    private static void ApplyHeaders(
        HttpRequestMessage req,
        ProviderConfig provider,
        string apiKey,
        bool includeGitHubAccept = false)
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
            // Header Accept github+json hanya dipakai pada endpoint katalog model, bukan streaming /chat/completions
            if (includeGitHubAccept)
            {
                req.Headers.Remove("Accept");
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            }
            req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        }

        foreach (var kv in provider.CustomHeaders)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            {
                var headerName = kv.Key.Trim();
                // Hapus nilai lama terlebih dahulu agar custom header tidak terduplikasi dengan header bawaan
                req.Headers.Remove(headerName);
                req.Headers.TryAddWithoutValidation(headerName, kv.Value.Trim());
            }
        }
    }

    private static string NormalizeBaseUrl(string url)
        => (string.IsNullOrWhiteSpace(url) ? "https://api.openai.com/v1" : url.Trim()).TrimEnd('/');

    private static string TruncateError(string raw)
        => raw.Length <= 400 ? raw : raw[..400] + "...";
}
