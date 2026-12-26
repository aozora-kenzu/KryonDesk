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
                TokenUsage? usage = null;
                var dataBuffer = new StringBuilder();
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

                    // Framing SSE standar: dispatch akumulasi multi-line data: saat baris kosong diterima
                    if (line.Length == 0)
                    {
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

                        foreach (var evt in ParseSseChunk(data, ref usage))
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

                // Flush sisa buffer SSE jika EOF terjadi tanpa baris kosong penutup
                if (dataBuffer.Length > 0)
                {
                    var remaining = dataBuffer.ToString().Trim();
                    dataBuffer.Clear();
                    if (!string.IsNullOrEmpty(remaining))
                    {
                        foreach (var evt in ParseSseChunk(remaining, ref usage))
                        {
                            yield return evt;
                            if (evt.Kind == AiStreamEventKind.Error)
                            {
                                yield break;
                            }
                        }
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
        const int maxPages = 10;
        var baseUrl = NormalizeBaseUrl(provider.BaseUrl);
        var list = new List<ModelDescriptor>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;

        for (var page = 0; page < maxPages; page++)
        {
            var url = string.IsNullOrEmpty(pageToken)
                ? $"{baseUrl}/v1beta/models"
                : $"{baseUrl}/v1beta/models?pageToken={Uri.EscapeDataString(pageToken)}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyHeaders(req, provider, apiKey);

            using var resp = await _http.SendAsync(req, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                var err = await resp.Content.ReadAsStringAsync(cancellationToken);
                throw new InvalidOperationException($"Failed to fetch Gemini models (HTTP {(int)resp.StatusCode}): {err}");
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken);
            var root = JsonNode.Parse(json) as JsonObject;
            if (root?["models"] is JsonArray models)
            {
                foreach (var item in models)
                {
                    if (item is not JsonObject itemObj) continue;
                    if (itemObj["supportedGenerationMethods"] is not JsonArray methods) continue;
                    var supportsGenerate = methods.Any(m =>
                        m is JsonValue mv &&
                        mv.TryGetValue<string>(out var methodName) &&
                        string.Equals(methodName, "generateContent", StringComparison.Ordinal));
                    if (!supportsGenerate) continue;

                    var fullName = itemObj["name"] is JsonValue nameVal && nameVal.TryGetValue<string>(out var n)
                        ? n
                        : string.Empty;
                    var id = fullName.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? fullName[7..] : fullName;
                    if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id)) continue;

                    var displayName = itemObj["displayName"] is JsonValue dispVal && dispVal.TryGetValue<string>(out var d) && !string.IsNullOrWhiteSpace(d)
                        ? d
                        : id;
                    var ctxLimit = TryReadInt(itemObj["inputTokenLimit"]);

                    var model = new ModelDescriptor
                    {
                        Id = id,
                        DisplayName = displayName,
                        ProviderId = provider.Id,
                        ProviderName = provider.Name,
                        ProviderKind = provider.Kind,
                        ContextWindow = ctxLimit > 0 ? ctxLimit : 1_048_576,
                        SupportsTools = true
                    };
                    ModelEffortDetector.Apply(model);
                    list.Add(model);
                }
            }

            var nextToken = root?["nextPageToken"] is JsonValue tokVal && tokVal.TryGetValue<string>(out var tok)
                ? tok.Trim()
                : null;
            if (string.IsNullOrEmpty(nextToken) || !seenTokens.Add(nextToken))
            {
                break;
            }
            pageToken = nextToken;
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
        if (root is not JsonObject rootObj) return events;

        if (rootObj["error"] is JsonObject errObj &&
            errObj["message"] is JsonValue errMsgVal &&
            errMsgVal.TryGetValue<string>(out var errMsg) &&
            errMsg.Length > 0)
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = errMsg });
            return events;
        }

        if (rootObj["usageMetadata"] is JsonObject um)
        {
            usage = new TokenUsage
            {
                InputTokens = TryReadInt(um["promptTokenCount"]),
                OutputTokens = TryReadInt(um["candidatesTokenCount"]),
                ReasoningTokens = TryReadInt(um["thoughtsTokenCount"])
            };
        }

        if (rootObj["candidates"] is not JsonArray { Count: > 0 } candidates ||
            candidates[0] is not JsonObject firstCandidate ||
            firstCandidate["content"] is not JsonObject contentObj ||
            contentObj["parts"] is not JsonArray parts)
        {
            return events;
        }

        foreach (var part in parts)
        {
            if (part is not JsonObject partObj) continue;
            var isThought = partObj["thought"] is JsonValue thoughtVal && thoughtVal.TryGetValue<bool>(out var thoughtFlag) && thoughtFlag;
            var text = partObj["text"] is JsonValue textVal && textVal.TryGetValue<string>(out var t) ? t : null;
            if (!string.IsNullOrEmpty(text))
            {
                events.Add(new AiStreamEvent
                {
                    Kind = isThought ? AiStreamEventKind.ReasoningDelta : AiStreamEventKind.TextDelta,
                    Text = text
                });
            }

            if (partObj["functionCall"] is JsonObject fc)
            {
                var name = fc["name"] is JsonValue nameVal && nameVal.TryGetValue<string>(out var n) ? n : string.Empty;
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

    private static int TryReadInt(JsonNode? node)
    {
        if (node is not JsonValue val) return 0;
        if (val.TryGetValue<int>(out var i)) return i;
        if (val.TryGetValue<long>(out var l)) return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
        if (val.TryGetValue<double>(out var d) && double.IsFinite(d)) return (int)Math.Clamp(Math.Round(d), int.MinValue, int.MaxValue);
        return 0;
    }

    internal static List<AiStreamEvent> ParseNonStreamingJsonResponse(string jsonBody)
    {
        var events = new List<AiStreamEvent>();
        if (string.IsNullOrWhiteSpace(jsonBody))
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = "Empty JSON response from Gemini." });
            return events;
        }

        JsonNode? root;
        try { root = JsonNode.Parse(jsonBody); }
        catch (Exception ex)
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = $"Invalid JSON response from Gemini: {ex.Message}" });
            return events;
        }

        TokenUsage? usage = null;
        if (root is JsonObject rootObj)
        {
            if (TryExtractNonStreamingError(rootObj, out var errMsg))
            {
                events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = errMsg });
                return events;
            }

            if (rootObj["candidates"] is not JsonArray)
            {
                events.Add(new AiStreamEvent
                {
                    Kind = AiStreamEventKind.Error,
                    Text = $"Unexpected JSON response instead of SSE stream: {(jsonBody.Length > 400 ? jsonBody[..400] + "..." : jsonBody)}"
                });
                return events;
            }

            foreach (var evt in ParseSseChunk(jsonBody, ref usage))
            {
                events.Add(evt);
                if (evt.Kind == AiStreamEventKind.Error) return events;
            }
        }
        else if (root is JsonArray arr)
        {
            foreach (var elem in arr)
            {
                if (elem is not JsonObject elemObj) continue;
                if (TryExtractNonStreamingError(elemObj, out var errMsg))
                {
                    events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Error, Text = errMsg });
                    return events;
                }

                foreach (var evt in ParseSseChunk(elemObj.ToJsonString(), ref usage))
                {
                    events.Add(evt);
                    if (evt.Kind == AiStreamEventKind.Error) return events;
                }
            }
        }
        else
        {
            events.Add(new AiStreamEvent
            {
                Kind = AiStreamEventKind.Error,
                Text = $"Unexpected JSON response instead of SSE stream: {(jsonBody.Length > 400 ? jsonBody[..400] + "..." : jsonBody)}"
            });
            return events;
        }

        if (usage is not null)
        {
            events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Usage, Usage = usage });
        }

        events.Add(new AiStreamEvent { Kind = AiStreamEventKind.Completed });
        return events;
    }

    private static bool TryExtractNonStreamingError(JsonObject rootObj, out string errorMessage)
    {
        errorMessage = string.Empty;
        if (rootObj["error"] is not { } errNode) return false;

        if (errNode is JsonObject errObj)
        {
            if (errObj["message"] is JsonValue msgVal && msgVal.TryGetValue<string>(out var msg) && !string.IsNullOrWhiteSpace(msg))
            {
                errorMessage = msg;
                return true;
            }
            errorMessage = errObj.ToJsonString();
            return true;
        }

        if (errNode is JsonValue strVal && strVal.TryGetValue<string>(out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            errorMessage = raw;
            return true;
        }

        errorMessage = errNode.ToJsonString();
        return true;
    }

    private static bool IsJsonContentType(string? mediaType)
        => string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
           || (mediaType is not null && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    private static string FormatRequestException(Exception ex)
        => ex is OperationCanceledException
            ? "Request timed out while waiting for Gemini."
            : ex.Message;

    internal static JsonObject BuildPayload(AiChatRequest request)
    {
        var contents = new JsonArray();
        for (var i = 0; i < request.Messages.Count; i++)
        {
            var msg = request.Messages[i];
            if (msg.Role == "tool" && msg.ToolResult is not null)
            {
                // Gabungkan semua functionResponse berturut-turut ke satu turn role=user (menghindari HTTP 400 INVALID_ARGUMENT)
                var responseParts = new JsonArray();
                while (i < request.Messages.Count &&
                       request.Messages[i].Role == "tool" &&
                       request.Messages[i].ToolResult is { } tr)
                {
                    responseParts.Add(new JsonObject
                    {
                        ["functionResponse"] = new JsonObject
                        {
                            ["name"] = tr.ToolName,
                            ["response"] = new JsonObject
                            {
                                ["result"] = tr.Content
                            }
                        }
                    });
                    i++;
                }
                i--;

                contents.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = responseParts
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
                ThinkingEffort.ExtraHigh or ThinkingEffort.Max => 24576,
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
                var headerName = kv.Key.Trim();
                // Hapus header lama agar custom header tidak terduplikasi dengan header bawaan
                req.Headers.Remove(headerName);
                req.Headers.TryAddWithoutValidation(headerName, kv.Value.Trim());
            }
        }
    }

    private static string NormalizeBaseUrl(string url)
    {
        var normalized = (string.IsNullOrWhiteSpace(url) ? "https://generativelanguage.googleapis.com" : url.Trim()).TrimEnd('/');
        // Normalisasi suffix /v1beta agar custom BaseUrl tidak membentuk path ganda /v1beta/v1beta/models
        while (normalized.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^7].TrimEnd('/');
        }
        return string.IsNullOrWhiteSpace(normalized) ? "https://generativelanguage.googleapis.com" : normalized;
    }
}
