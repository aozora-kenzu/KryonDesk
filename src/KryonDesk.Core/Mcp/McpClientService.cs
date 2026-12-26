using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using KryonDesk.Core.Agy;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.Core.Mcp;

// Client JSON-RPC 2.0 MCP (Stdio & Streamable HTTP) untuk discovery dan pemanggilan plugin tools
public sealed class McpClientService : IDisposable
{
    private const string McpProtocolVersion = "2025-03-26";
    private const int MaxToolDiscoveryPages = 10;
    private static readonly TimeSpan DefaultDiscoverTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DefaultToolCallTimeout = TimeSpan.FromSeconds(90);

    private readonly HttpClient _http;
    private readonly AppLogService _log;
    private readonly ConcurrentDictionary<string, StdioSession> _stdioPool = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, HttpSessionState> _httpSessions = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    private sealed class StdioSession : IDisposable
    {
        public required string Fingerprint { get; init; }
        public required Process Process { get; init; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        private int _nextId = 1; // ID 1 dipakai oleh handshake initialize

        public int NextRequestId() => Interlocked.Increment(ref _nextId);

        public bool IsAlive
        {
            get
            {
                try { return !Process.HasExited; }
                catch { return false; }
            }
        }

        public void Dispose()
        {
            TerminateProcessSafely(Process);
            Gate.Dispose();
        }
    }

    private sealed class HttpSessionState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public string EndpointUrl { get; set; } = string.Empty;
        public string? SessionId { get; set; }
        public bool Initialized { get; set; }
        private int _nextId = 1;

        public int NextRequestId() => Interlocked.Increment(ref _nextId);
    }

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
        if (_disposed)
        {
            return (true, "MCP client service has been disposed.");
        }

        try
        {
            JsonNode? argsNode;
            try { argsNode = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson); }
            catch (Exception ex)
            {
                return (true, $"Invalid JSON arguments for MCP tool '{toolName}': {ex.Message}");
            }

            if (plugin.Transport == McpTransport.Http)
            {
                return await CallHttpToolAsync(plugin, toolName, argsNode, cancellationToken);
            }

            return await CallStdioToolAsync(plugin, toolName, argsNode, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (true, $"MCP tool '{toolName}' timed out after {(int)DefaultToolCallTimeout.TotalSeconds}s.");
        }
        catch (Exception ex)
        {
            return (true, $"MCP error: {ex.Message}");
        }
    }

    private async Task<(bool IsError, string Output)> CallStdioToolAsync(
        McpPluginConfig plugin,
        string toolName,
        JsonNode? argsNode,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(plugin.Command))
        {
            return (true, "Command is required for Stdio transport.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(DefaultToolCallTimeout);
        var ct = timeoutCts.Token;

        var sessionKey = string.IsNullOrWhiteSpace(plugin.Id) ? $"{plugin.Name}|{plugin.Command}" : plugin.Id;
        var fingerprint = BuildStdioFingerprint(plugin);

        var session = await GetOrCreateStdioSessionAsync(sessionKey, fingerprint, plugin, ct);
        await session.Gate.WaitAsync(ct);
        var invalidateSession = false;
        try
        {
            if (!session.IsAlive)
            {
                invalidateSession = true;
                throw new InvalidOperationException("MCP Stdio process terminated unexpectedly.");
            }

            var reqId = session.NextRequestId();
            var callReq = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = reqId,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = toolName,
                    ["arguments"] = argsNode
                }
            };

            await WriteStdioLineAsync(session.Process, callReq.ToJsonString(), ct);
            var respNode = await ReadJsonResponseAsync(session.Process, reqId, ct);
            if (respNode is null)
            {
                invalidateSession = true;
                return (true, "MCP server closed without returning tool result.");
            }

            return ExtractToolCallResult(respNode);
        }
        catch
        {
            invalidateSession = true;
            throw;
        }
        finally
        {
            session.Gate.Release();
            if (invalidateSession)
            {
                InvalidateStdioSession(sessionKey, session);
            }
        }
    }

    private async Task<StdioSession> GetOrCreateStdioSessionAsync(
        string sessionKey,
        string fingerprint,
        McpPluginConfig plugin,
        CancellationToken ct)
    {
        if (_stdioPool.TryGetValue(sessionKey, out var existing))
        {
            if (existing.IsAlive && string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return existing;
            }
            InvalidateStdioSession(sessionKey, existing);
        }

        var proc = StartStdioProcess(plugin);
        try
        {
            await SendInitializeAsync(proc, ct);
        }
        catch
        {
            TerminateProcessSafely(proc);
            throw;
        }

        var created = new StdioSession
        {
            Fingerprint = fingerprint,
            Process = proc
        };

        if (_stdioPool.TryAdd(sessionKey, created))
        {
            return created;
        }

        // Jika thread paralel lebih dulu membuat sesi, gunakan yang sudah ada dan bersihkan duplikat
        created.Dispose();
        return _stdioPool.TryGetValue(sessionKey, out var winner) ? winner : throw new InvalidOperationException("Failed to initialize MCP Stdio session.");
    }

    private void InvalidateStdioSession(string sessionKey, StdioSession session)
    {
        if (_stdioPool.TryRemove(new KeyValuePair<string, StdioSession>(sessionKey, session)))
        {
            session.Dispose();
        }
    }

    private async Task<(bool IsError, string Output)> CallHttpToolAsync(
        McpPluginConfig plugin,
        string toolName,
        JsonNode? argsNode,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(plugin.EndpointUrl))
        {
            return (true, "Endpoint URL is required for HTTP transport.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DefaultToolCallTimeout);

        var session = await EnsureHttpInitializedAsync(plugin, timeoutCts.Token);
        var reqId = session.NextRequestId();
        var callReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = reqId,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = argsNode
            }
        };

        // Nonaktifkan auto-retry untuk HTTP tools/call agar aksi non-idempoten tidak dieksekusi ganda
        var (status, respNode, _) = await PostHttpJsonRpcAsync(plugin.EndpointUrl, callReq, session.SessionId, reqId, timeoutCts.Token, allowRetry: false);
        if (status == HttpStatusCode.NotFound && !string.IsNullOrEmpty(session.SessionId))
        {
            // Sesuai spec Streamable HTTP: 404 menandakan session kedaluwarsa, lakukan initialize ulang sekali
            ResetHttpSession(plugin);
            session = await EnsureHttpInitializedAsync(plugin, timeoutCts.Token);
            reqId = session.NextRequestId();
            callReq["id"] = reqId;
            (_, respNode, _) = await PostHttpJsonRpcAsync(plugin.EndpointUrl, callReq, session.SessionId, reqId, timeoutCts.Token, allowRetry: false);
        }

        return ExtractToolCallResult(respNode);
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
            timeoutCts.CancelAfter(DefaultDiscoverTimeout);

            await SendInitializeAsync(proc, timeoutCts.Token);

            var allTools = new List<McpToolDefinition>();
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            var reqId = 2;

            for (var page = 0; page < MaxToolDiscoveryPages; page++)
            {
                var reqParams = new JsonObject();
                if (!string.IsNullOrEmpty(cursor))
                {
                    reqParams["cursor"] = cursor;
                }

                var listReq = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = reqId,
                    ["method"] = "tools/list",
                    ["params"] = reqParams
                };
                await WriteStdioLineAsync(proc, listReq.ToJsonString(), timeoutCts.Token);

                var respNode = await ReadJsonResponseAsync(proc, reqId, timeoutCts.Token);
                reqId++;
                if (respNode is null)
                {
                    if (page == 0)
                    {
                        return (false, [], "No tools/list response received from MCP server.");
                    }
                    _log.Warn("MCP", $"Plugin '{plugin.Name}' tools/list pagination stopped early on page {page + 1} (no response).");
                    break;
                }

                if (TryExtractJsonRpcError(respNode, out var errMsg))
                {
                    return (false, [], $"MCP error: {errMsg}");
                }

                foreach (var tool in ParseToolsList(respNode))
                {
                    if (seenNames.Add(tool.Name))
                    {
                        allTools.Add(tool);
                    }
                }

                var nextCursor = ExtractNextCursor(respNode);
                if (string.IsNullOrEmpty(nextCursor) || !seenCursors.Add(nextCursor))
                {
                    break;
                }
                cursor = nextCursor;
            }

            return (true, allTools, $"Connected ({allTools.Count} tools)");
        }
        finally
        {
            TerminateProcessSafely(proc);
        }
    }

    private async Task<(bool, List<McpToolDefinition>, string)> DiscoverHttpAsync(McpPluginConfig plugin, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(plugin.EndpointUrl))
        {
            return (false, [], "Endpoint URL is required for HTTP transport.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DefaultDiscoverTimeout);

        var session = await EnsureHttpInitializedAsync(plugin, timeoutCts.Token);
        var allTools = new List<McpToolDefinition>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;

        for (var page = 0; page < MaxToolDiscoveryPages; page++)
        {
            var reqParams = new JsonObject();
            if (!string.IsNullOrEmpty(cursor))
            {
                reqParams["cursor"] = cursor;
            }

            var reqId = session.NextRequestId();
            var listReq = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = reqId,
                ["method"] = "tools/list",
                ["params"] = reqParams
            };

            var (status, respNode, _) = await PostHttpJsonRpcAsync(plugin.EndpointUrl, listReq, session.SessionId, reqId, timeoutCts.Token);
            if (status == HttpStatusCode.NotFound && !string.IsNullOrEmpty(session.SessionId))
            {
                ResetHttpSession(plugin);
                session = await EnsureHttpInitializedAsync(plugin, timeoutCts.Token);
                reqId = session.NextRequestId();
                listReq["id"] = reqId;
                (_, respNode, _) = await PostHttpJsonRpcAsync(plugin.EndpointUrl, listReq, session.SessionId, reqId, timeoutCts.Token);
            }

            if (respNode is null)
            {
                if (page == 0)
                {
                    return (false, [], "No tools/list response received from MCP server.");
                }
                _log.Warn("MCP", $"Plugin '{plugin.Name}' HTTP tools/list pagination stopped early on page {page + 1} (no response).");
                break;
            }

            if (TryExtractJsonRpcError(respNode, out var errMsg))
            {
                return (false, [], $"MCP error: {errMsg}");
            }

            foreach (var tool in ParseToolsList(respNode))
            {
                if (seenNames.Add(tool.Name))
                {
                    allTools.Add(tool);
                }
            }

            var nextCursor = ExtractNextCursor(respNode);
            if (string.IsNullOrEmpty(nextCursor) || !seenCursors.Add(nextCursor))
            {
                break;
            }
            cursor = nextCursor;
        }

        return (true, allTools, $"Connected ({allTools.Count} tools)");
    }

    private async Task<HttpSessionState> EnsureHttpInitializedAsync(McpPluginConfig plugin, CancellationToken ct)
    {
        var key = string.IsNullOrWhiteSpace(plugin.Id) ? plugin.EndpointUrl.Trim() : plugin.Id;
        var state = _httpSessions.GetOrAdd(key, _ => new HttpSessionState { EndpointUrl = plugin.EndpointUrl.Trim() });

        await state.Gate.WaitAsync(ct);
        try
        {
            if (state.Initialized &&
                string.Equals(state.EndpointUrl, plugin.EndpointUrl.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return state;
            }

            state.EndpointUrl = plugin.EndpointUrl.Trim();
            state.SessionId = null;
            state.Initialized = false;

            var initReq = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = McpProtocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject
                    {
                        ["name"] = "KryonDesk",
                        ["version"] = GitHubUpdateService.CurrentVersion
                    }
                }
            };

            var (_, initResp, returnedSessionId) = await PostHttpJsonRpcAsync(
                plugin.EndpointUrl,
                initReq,
                sessionId: null,
                expectedId: 1,
                ct);

            if (TryExtractJsonRpcError(initResp, out var initErrMsg))
            {
                throw new InvalidOperationException($"MCP HTTP initialize failed: {initErrMsg}");
            }

            state.SessionId = returnedSessionId;

            var notify = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/initialized"
            };
            await PostHttpJsonRpcAsync(plugin.EndpointUrl, notify, state.SessionId, expectedId: null, ct, allowEmptyResponse: true);

            state.Initialized = true;
            return state;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private void ResetHttpSession(McpPluginConfig plugin)
    {
        var key = string.IsNullOrWhiteSpace(plugin.Id) ? plugin.EndpointUrl.Trim() : plugin.Id;
        if (_httpSessions.TryGetValue(key, out var state))
        {
            state.Initialized = false;
            state.SessionId = null;
        }
    }

    private async Task<(HttpStatusCode Status, JsonNode? Body, string? SessionId)> PostHttpJsonRpcAsync(
        string url,
        JsonObject payload,
        string? sessionId,
        int? expectedId,
        CancellationToken ct,
        bool allowEmptyResponse = false,
        bool allowRetry = true)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (allowRetry)
        {
            // Operasi MCP read-only/handshake (initialize, tools/list) bersifat idempoten sehingga opt-in penuh aman
            req.Options.Set(ResilientHttpHandler.AllowRetryKey, true);
            req.Options.Set(ResilientHttpHandler.AllowTransportRetryKey, true);
        }
        else
        {
            req.Options.Set(ResilientHttpHandler.AllowRetryKey, false);
        }
        // Header wajib Streamable HTTP MCP (mencegah HTTP 406 Not Acceptable pada TS/Python SDK)
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", McpProtocolVersion);
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }

        using var resp = await _http.SendAsync(req, ct);
        var respSessionId = resp.Headers.TryGetValues("Mcp-Session-Id", out var sessionVals)
            ? sessionVals.FirstOrDefault()
            : null;

        if (resp.StatusCode == HttpStatusCode.NotFound && !string.IsNullOrWhiteSpace(sessionId))
        {
            return (resp.StatusCode, null, respSessionId);
        }

        resp.EnsureSuccessStatusCode();

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(body))
        {
            if (allowEmptyResponse || resp.StatusCode == HttpStatusCode.Accepted || resp.StatusCode == HttpStatusCode.NoContent)
            {
                return (resp.StatusCode, null, respSessionId);
            }
            return (resp.StatusCode, null, respSessionId);
        }

        var contentType = resp.Content.Headers.ContentType?.MediaType;
        var parsed = ParseHttpResponseBody(body, contentType, expectedId);
        return (resp.StatusCode, parsed, respSessionId);
    }

    // Parse respons Streamable HTTP baik berupa application/json maupun text/event-stream (SSE)
    internal static JsonNode? ParseHttpResponseBody(string body, string? contentType, int? expectedId = null)
    {
        var isSse = string.Equals(contentType, "text/event-stream", StringComparison.OrdinalIgnoreCase)
                    || body.TrimStart().StartsWith("event:", StringComparison.OrdinalIgnoreCase)
                    || body.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase);

        if (!isSse)
        {
            return JsonNode.Parse(body);
        }

        JsonNode? lastResultOrError = null;
        var dataLines = new List<string>();

        void ProcessBufferedEvent()
        {
            if (dataLines.Count == 0) return;
            var payload = string.Join("\n", dataLines).Trim();
            dataLines.Clear();
            if (string.IsNullOrEmpty(payload) || string.Equals(payload, "[DONE]", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            try
            {
                var node = JsonNode.Parse(payload);
                if (node is JsonObject obj)
                {
                    if (expectedId.HasValue && MatchesJsonRpcId(obj["id"], expectedId.Value) && obj["method"] is null)
                    {
                        lastResultOrError = obj;
                    }
                    else if (obj["result"] is not null || obj["error"] is not null)
                    {
                        lastResultOrError ??= obj;
                    }
                }
            }
            catch
            {
                // Abaikan frame SSE non-JSON (mis. keepalive atau komentar)
            }
        }

        foreach (var rawLine in body.Replace("\r\n", "\n").Split('\n'))
        {
            if (rawLine.Length == 0)
            {
                ProcessBufferedEvent();
                continue;
            }
            if (rawLine.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var dataPart = rawLine.Length > 5 && rawLine[5] == ' ' ? rawLine[6..] : rawLine[5..];
                dataLines.Add(dataPart);
            }
        }
        ProcessBufferedEvent();

        return lastResultOrError;
    }

    internal static ProcessStartInfo BuildStdioStartInfo(McpPluginConfig plugin)
    {
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var resolvedCmd = ResolveExecutablePath(plugin.Command);
        var isBatchScript = resolvedCmd.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                            || resolvedCmd.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

        ProcessStartInfo psi;
        if (isBatchScript)
        {
            // Di Windows, CreateProcess tidak dapat mengeksekusi .cmd/.bat (npx, npm, pnpm) tanpa cmd.exe /d /v:off /c
            var cmdExe = Environment.GetEnvironmentVariable("ComSpec");
            if (string.IsNullOrWhiteSpace(cmdExe)) cmdExe = "cmd.exe";
            var argTokens = SplitCommandArguments(plugin.Arguments);
            psi = new ProcessStartInfo(cmdExe, AgyAcpClient.BuildCmdBatchArguments(resolvedCmd, argTokens));
        }
        else
        {
            psi = new ProcessStartInfo(resolvedCmd, plugin.Arguments);
        }

        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.StandardInputEncoding = utf8NoBom;
        psi.StandardOutputEncoding = utf8NoBom;
        psi.StandardErrorEncoding = utf8NoBom;

        foreach (var kv in plugin.EnvironmentVariables)
        {
            psi.Environment[kv.Key] = kv.Value;
        }

        return psi;
    }

    private Process StartStdioProcess(McpPluginConfig plugin)
    {
        var psi = BuildStdioStartInfo(plugin);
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
        // Gunakan LF (\n) standar NDJSON MCP untuk stdin
        proc.StandardInput.NewLine = "\n";
        proc.BeginErrorReadLine();
        return proc;
    }

    internal static string ResolveExecutablePath(string command)
    {
        var trimmed = (command ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrEmpty(trimmed)) return string.Empty;

        if (File.Exists(trimmed))
        {
            return trimmed;
        }

        // Bila sudah berupa path dengan folder tapi tanpa ekstensi, coba ekstensi PATHEXT
        var pathExtRaw = Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT;.COM";
        var extensions = pathExtRaw
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (trimmed.Contains(Path.DirectorySeparatorChar) || trimmed.Contains(Path.AltDirectorySeparatorChar))
        {
            foreach (var ext in extensions)
            {
                var candidate = trimmed + ext;
                if (File.Exists(candidate)) return candidate;
            }
            return trimmed;
        }

        var hasExtension = Path.HasExtension(trimmed);
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = rawDir.Trim('"');
            if (string.IsNullOrWhiteSpace(dir)) continue;

            if (hasExtension)
            {
                var direct = Path.Combine(dir, trimmed);
                if (File.Exists(direct)) return direct;
            }
            else
            {
                foreach (var ext in extensions)
                {
                    var candidate = Path.Combine(dir, trimmed + ext);
                    if (File.Exists(candidate)) return candidate;
                }
                var bare = Path.Combine(dir, trimmed);
                if (File.Exists(bare)) return bare;
            }
        }

        return trimmed;
    }

    private static List<string> SplitCommandArguments(string? rawArgs)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(rawArgs)) return result;

        var current = new StringBuilder();
        var activeQuote = '\0';
        var hasToken = false;

        for (var i = 0; i < rawArgs.Length; i++)
        {
            var ch = rawArgs[i];
            if (activeQuote != '\0')
            {
                if (ch == '\\' && i + 1 < rawArgs.Length && rawArgs[i + 1] == activeQuote)
                {
                    current.Append(rawArgs[++i]);
                }
                else if (ch == activeQuote)
                {
                    activeQuote = '\0';
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch is '"' or '\'')
            {
                activeQuote = ch;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (hasToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(ch);
                hasToken = true;
            }
        }

        if (hasToken) result.Add(current.ToString());
        return result;
    }

    private static async Task WriteStdioLineAsync(Process proc, string json, CancellationToken ct)
    {
        await proc.StandardInput.WriteLineAsync(json.AsMemory(), ct);
        await proc.StandardInput.FlushAsync(ct);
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
                ["protocolVersion"] = McpProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "KryonDesk", ["version"] = GitHubUpdateService.CurrentVersion }
            }
        };
        await WriteStdioLineAsync(proc, init.ToJsonString(), ct);
        var initResp = await ReadJsonResponseAsync(proc, 1, ct);
        if (initResp is null)
        {
            throw new InvalidOperationException("MCP server closed before completing initialize handshake.");
        }
        if (TryExtractJsonRpcError(initResp, out var errMsg))
        {
            throw new InvalidOperationException($"MCP initialize error: {errMsg}");
        }

        var notify = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" };
        await WriteStdioLineAsync(proc, notify.ToJsonString(), ct);
    }

    private static Task<JsonNode?> ReadJsonResponseAsync(Process proc, int expectedId, CancellationToken ct)
        => ReadJsonResponseAsync(proc.StandardOutput, proc.StandardInput, expectedId, ct);

    internal static async Task<JsonNode?> ReadJsonResponseAsync(
        StreamReader reader,
        StreamWriter? writer,
        int expectedId,
        CancellationToken ct)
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
                if (node is not JsonObject obj)
                {
                    continue;
                }

                // Abaikan notifikasi server; jika inbound request memiliki "id" (mis. ping/roots/list), balas agar server tidak deadlock
                if (obj.ContainsKey("method"))
                {
                    var methodName = obj["method"] is JsonValue mv && mv.TryGetValue<string>(out var mStr) ? mStr : string.Empty;
                    if (obj["id"] is { } inboundId && writer is not null)
                    {
                        await ReplyToInboundRequestAsync(writer, inboundId, methodName, ct);
                    }
                    continue;
                }

                if (MatchesJsonRpcId(obj["id"], expectedId))
                {
                    return obj;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch { /* abaikan baris bukan JSON-RPC */ }
        }
        return null;
    }

    private static async Task ReplyToInboundRequestAsync(StreamWriter writer, JsonNode inboundId, string methodName, CancellationToken ct)
    {
        JsonObject response;
        if (string.Equals(methodName, "ping", StringComparison.OrdinalIgnoreCase))
        {
            response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = inboundId.DeepClone(),
                ["result"] = new JsonObject()
            };
        }
        else
        {
            response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = inboundId.DeepClone(),
                ["error"] = new JsonObject
                {
                    ["code"] = -32601,
                    ["message"] = $"Method '{methodName}' is not implemented by KryonDesk MCP client."
                }
            };
        }

        try
        {
            await writer.WriteLineAsync(response.ToJsonString().AsMemory(), ct);
            await writer.FlushAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Abaikan error jika stdin sudah ditutup oleh server
        }
    }

    internal static bool MatchesJsonRpcId(JsonNode? idNode, int expectedId)
    {
        if (idNode is not JsonValue val) return false;
        if (val.TryGetValue<long>(out var longId)) return longId == expectedId;
        if (val.TryGetValue<int>(out var intId)) return intId == expectedId;
        if (val.TryGetValue<double>(out var dblId) && double.IsFinite(dblId) && Math.Floor(dblId) == dblId)
        {
            return (long)dblId == expectedId;
        }
        if (val.TryGetValue<string>(out var strId) &&
            long.TryParse(strId, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed == expectedId;
        }
        return false;
    }

    private static bool TryExtractJsonRpcError(JsonNode? node, out string errorMessage)
    {
        errorMessage = string.Empty;
        if (node is not JsonObject rootObj || rootObj["error"] is not { } errNode)
        {
            return false;
        }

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

        if (errNode is JsonValue strVal && strVal.TryGetValue<string>(out var rawStr) && !string.IsNullOrWhiteSpace(rawStr))
        {
            errorMessage = rawStr;
            return true;
        }

        errorMessage = errNode.ToJsonString();
        return true;
    }

    private static string BuildStdioFingerprint(McpPluginConfig plugin)
    {
        var sb = new StringBuilder();
        sb.Append(plugin.Command).Append('\u001f').Append(plugin.Arguments);
        foreach (var kv in plugin.EnvironmentVariables.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            sb.Append('\u001f').Append(kv.Key).Append('=').Append(kv.Value);
        }
        return sb.ToString();
    }

    private static void TerminateProcessSafely(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1500);
            }
        }
        catch { }
        try { proc.CancelErrorRead(); } catch { }
        try { proc.Dispose(); } catch { }
    }

    private static string? ExtractNextCursor(JsonNode? node)
    {
        if (node is JsonObject rootObj &&
            rootObj["result"] is JsonObject resObj &&
            resObj["nextCursor"] is JsonValue curVal &&
            curVal.TryGetValue<string>(out var cursor) &&
            !string.IsNullOrWhiteSpace(cursor))
        {
            return cursor.Trim();
        }
        return null;
    }

    private static string? TryReadString(JsonNode? node)
        => node is JsonValue val && val.TryGetValue<string>(out var s) ? s : null;

    private static List<McpToolDefinition> ParseToolsList(JsonNode? node)
    {
        var list = new List<McpToolDefinition>();
        if (node is not JsonObject rootObj ||
            rootObj["result"] is not JsonObject resObj ||
            resObj["tools"] is not JsonArray arr)
        {
            return list;
        }

        foreach (var item in arr)
        {
            if (item is not JsonObject itemObj) continue;
            var name = TryReadString(itemObj["name"]);
            if (string.IsNullOrWhiteSpace(name)) continue;
            var annotations = itemObj["annotations"] as JsonObject;
            bool? readOnlyHint = annotations?["readOnlyHint"] is JsonValue ro && ro.TryGetValue<bool>(out var roFlag)
                ? roFlag
                : null;
            bool? destructiveHint = annotations?["destructiveHint"] is JsonValue dest && dest.TryGetValue<bool>(out var destFlag)
                ? destFlag
                : null;
            list.Add(new McpToolDefinition
            {
                Name = name,
                Description = TryReadString(itemObj["description"]) ?? string.Empty,
                InputSchemaJson = itemObj["inputSchema"]?.ToJsonString() ?? "{\"type\":\"object\",\"properties\":{}}",
                ReadOnlyHint = readOnlyHint,
                DestructiveHint = destructiveHint
            });
        }
        return list;
    }

    private static (bool IsError, string Output) ExtractToolCallResult(JsonNode? node)
    {
        if (TryExtractJsonRpcError(node, out var errMsg))
        {
            return (true, errMsg);
        }

        var resObj = node is JsonObject rootObj ? rootObj["result"] as JsonObject : null;
        var isError = resObj?["isError"] is JsonValue errVal && errVal.TryGetValue<bool>(out var errFlag) && errFlag;
        if (resObj?["content"] is JsonArray content)
        {
            var sb = new StringBuilder();
            foreach (var item in content)
            {
                if (item is not JsonObject obj) continue;

                var text = TryReadString(obj["text"]);
                if (!string.IsNullOrEmpty(text))
                {
                    sb.AppendLine(text);
                    continue;
                }

                var itemType = TryReadString(obj["type"]);
                if (string.Equals(itemType, "resource", StringComparison.OrdinalIgnoreCase) &&
                    obj["resource"] is JsonObject resItem)
                {
                    var uri = TryReadString(resItem["uri"]);
                    var resText = TryReadString(resItem["text"]);
                    var resBlob = TryReadString(resItem["blob"]);
                    var resMime = TryReadString(resItem["mimeType"]);
                    if (!string.IsNullOrEmpty(resText))
                    {
                        sb.AppendLine(string.IsNullOrWhiteSpace(uri) ? resText : $"[resource: {uri}]\n{resText}");
                    }
                    else if (!string.IsNullOrEmpty(resBlob))
                    {
                        var mimePart = string.IsNullOrWhiteSpace(resMime) ? "application/octet-stream" : resMime;
                        var uriPart = string.IsNullOrWhiteSpace(uri) ? string.Empty : $", uri={uri}";
                        sb.AppendLine($"[resource blob: {mimePart}{uriPart}, {resBlob.Length} base64 chars]");
                    }
                    else
                    {
                        sb.AppendLine(resItem.ToJsonString());
                    }
                }
                else if (string.Equals(itemType, "image", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(itemType, "audio", StringComparison.OrdinalIgnoreCase))
                {
                    var mime = TryReadString(obj["mimeType"]) ?? (itemType!.Equals("image", StringComparison.OrdinalIgnoreCase) ? "image/*" : "audio/*");
                    var data = TryReadString(obj["data"]);
                    sb.AppendLine(data is not null
                        ? $"[{itemType!.ToLowerInvariant()}: {mime}, {data.Length} base64 chars]"
                        : $"[{itemType!.ToLowerInvariant()}: {mime}]");
                }
                else if (!string.IsNullOrWhiteSpace(itemType))
                {
                    sb.AppendLine(obj.ToJsonString());
                }
            }
            if (sb.Length > 0)
            {
                return (isError, sb.ToString().Trim());
            }
        }

        if (resObj?["structuredContent"] is JsonNode structured)
        {
            return (isError, structured.ToJsonString());
        }

        return (isError, (node is JsonObject rObj ? rObj["result"] : null)?.ToJsonString() ?? string.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var kv in _stdioPool)
        {
            if (_stdioPool.TryRemove(kv.Key, out var session))
            {
                session.Dispose();
            }
        }
        _httpSessions.Clear();
    }
}
