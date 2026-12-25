using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Automations;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Copilot;
using KryonDesk.Core.Git;
using KryonDesk.Core.Markdown;
using KryonDesk.Core.Mcp;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.Core.Tests;

public sealed class HighPriorityBugFixesTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return handler(request, CallCount, cancellationToken);
        }
    }

    // ==================== BUG-T11 ====================

    [Fact]
    public async Task InteractiveTerminalService_ParallelStdoutAndStderr_PreservesAllLinesAndSafeIsRunning()
    {
        var redactor = new SecretRedactor();
        using var terminal = new InteractiveTerminalService(redactor);
        Assert.False(terminal.IsRunning);

        var lines = new List<string>();
        // Sengaja memakai List<string> non-thread-safe untuk memastikan callback onOutputLine sudah tersinkronisasi
        var res = await terminal.RunCommandAsync(
            "1..25 | ForEach-Object { Write-Output \"out-$_\"; [Console]::Error.WriteLine(\"err-$_\") }",
            Environment.CurrentDirectory,
            (line, _) => lines.Add(line));

        Assert.Equal(0, res.ExitCode);
        Assert.False(res.WasCancelled);
        Assert.False(terminal.IsRunning);
        Assert.Equal(50, lines.Count);
        Assert.Contains("out-1", lines);
        Assert.Contains("err-25", lines);
    }

    // ==================== BUG-T12 & BUG-T16 ====================

    [Fact]
    public async Task GitService_RejectsOptionInjectionBranchAndTraversalWorktreeName()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-git-t12-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var git = new GitService();
            var (okCheckout, msgCheckout) = await git.CheckoutBranchAsync(dir, "--orphan");
            Assert.False(okCheckout);
            Assert.NotEmpty(msgCheckout);

            var (okWt, _, _, msgWt) = await git.CreateWorktreeAsync(dir, "../../evil");
            Assert.False(okWt);
            Assert.NotEmpty(msgWt);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void GitService_ParsePorcelainStatusZ_HandlesSpacesUnicodeAndRenames()
    {
        var porcelain = "M  café file.txt\0R  new name.cs\0old name.cs\0?? spaced dir/file -> arrow.md\0";
        var changes = GitService.ParsePorcelainStatusZ(porcelain);

        Assert.Equal(3, changes.Count);
        Assert.Equal("café file.txt", changes[0].RelativePath);
        Assert.Equal("new name.cs", changes[1].RelativePath);
        Assert.Equal("spaced dir/file -> arrow.md", changes[2].RelativePath);
    }

    // ==================== BUG-T15 ====================

    [Fact]
    public void DiagramSvgRenderer_TrySanitizeRawSvg_StripsActiveContentAndUnsafeLinks()
    {
        const string withProcessingInstruction = """
            <?xml-stylesheet type="text/xsl" href="evil.xsl"?>
            <svg xmlns="http://www.w3.org/2000/svg" width="100" height="100"></svg>
            """;
        var piOk = DiagramSvgRenderer.TrySanitizeRawSvg(withProcessingInstruction, out _, out var piErr);
        Assert.False(piOk);
        Assert.Contains("xml-stylesheet", piErr ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        const string malicious = """
            <svg xmlns="http://www.w3.org/2000/svg" width="100" height="100">
              <defs><circle id="safe-id" cx="20" cy="20" r="5" fill="#00f"/></defs>
              <style>@import url("https://evil.example/a.css");</style>
              <script>alert(1)</script>
              <animate attributeName="x" from="0" to="10" dur="1s" />
              <set attributeName="visibility" to="visible" />
              <image href="https://evil.example/track.png" />
              <a href="javascript:alert(1)"><rect x="1" y="1" width="10" height="10" fill="#fff"/></a>
              <rect x="2" y="2" width="10" height="10" fill="#0f0"/>
              <use href="#safe-id"/>
              <use href="https://evil.example/x.svg#bad"/>
            </svg>
            """;

        var ok = DiagramSvgRenderer.TrySanitizeRawSvg(malicious, out var sanitized, out var err);
        Assert.True(ok, err);
        Assert.DoesNotContain("<style", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<animate", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<set", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<image", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<a ", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("evil.example", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#safe-id", sanitized, StringComparison.Ordinal);
        Assert.Contains("<rect", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<circle", sanitized, StringComparison.OrdinalIgnoreCase);
    }

    // ==================== BUG-T18 ====================

    [Fact]
    public void ProjectContextService_CompactConversation_AlwaysStartsWithUserAndAlternatesRoles()
    {
        var messages = new List<ChatMessage>();
        for (var i = 1; i <= 8; i++)
        {
            messages.Add(new ChatMessage
            {
                Role = i % 2 == 1 ? "user" : "assistant",
                Content = $"Message {i} " + new string('a', 300)
            });
        }

        var outcome = ProjectContextService.CompactConversation(messages, keepRecentCount: 3);
        Assert.True(outcome.Compacted);
        Assert.Equal("user", messages[0].Role);
        for (var i = 1; i < messages.Count; i++)
        {
            Assert.NotEqual(messages[i - 1].Role, messages[i].Role);
        }
    }

    // ==================== BUG-T19, T21, T22, T23 ====================

    [Fact]
    public void OpenAiCompatibleClient_ParseSseChunk_HandlesMissingIndexRepeatedNameAndMixedTypes()
    {
        var acc = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();
        TokenUsage? usage = null;

        // Dua tool call berbeda tanpa field "index" tidak boleh kolisi di indeks 0
        var chunk1 = """{"choices":[{"delta":{"tool_calls":[{"id":"call_1","function":{"name":"read_file","arguments":"{\"path\":\"a\"}"}}]}}]}""";
        var chunk2 = """{"choices":[{"delta":{"tool_calls":[{"id":"call_1","function":{"name":"read_file","arguments":""}}]}}]}""";
        var chunk3 = """{"choices":[{"delta":{"tool_calls":[{"id":"call_2","function":{"name":"list_directory","arguments":"{}"}}]}}],"usage":{"prompt_tokens":10.0,"completion_tokens":5.0,"total_tokens":15.0}}""";

        OpenAiCompatibleClient.ParseSseChunk(chunk1, acc, ref usage);
        OpenAiCompatibleClient.ParseSseChunk(chunk2, acc, ref usage);
        OpenAiCompatibleClient.ParseSseChunk(chunk3, acc, ref usage);

        Assert.Equal(2, acc.Count);
        Assert.Equal("read_file", acc[0].Name);
        Assert.Equal("call_2", acc[1].Id);
        Assert.Equal("list_directory", acc[1].Name);
        Assert.NotNull(usage);
        Assert.Equal(15, usage!.TotalTokens);

        // Non-streaming HTTP 200 error JSON harus menghasilkan Error event
        var nonStreamEvents = OpenAiCompatibleClient.ParseNonStreamingJsonResponse("""{"error":{"message":"quota exceeded"}}""");
        Assert.Contains(nonStreamEvents, e => e.Kind == AiStreamEventKind.Error && e.Text.Contains("quota exceeded"));
    }

    [Fact]
    public void AnthropicClient_ParseSseEvent_PreservesThinkingSignatureAndInitialToolInput()
    {
        var activeTools = new Dictionary<int, (string Id, string Name, StringBuilder Json)>();
        var initialInputs = new Dictionary<int, string>();
        var usage = new TokenUsage();

        var sigEvents = AnthropicClient.ParseSseEvent(
            "content_block_delta",
            """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig_abc123"}}""",
            activeTools, usage, initialInputs);
        Assert.Contains(sigEvents, e => e.Kind == AiStreamEventKind.ReasoningSignature && (e.Signature == "sig_abc123" || e.Text == "sig_abc123"));

        AnthropicClient.ParseSseEvent(
            "content_block_start",
            """{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_1","name":"read_file","input":{"path":"README.md"}}}""",
            activeTools, usage, initialInputs);
        var stopEvents = AnthropicClient.ParseSseEvent(
            "content_block_stop",
            """{"type":"content_block_stop","index":1}""",
            activeTools, usage, initialInputs);

        var toolEvt = Assert.Single(stopEvents, e => e.Kind == AiStreamEventKind.ToolCallCompleted);
        Assert.Contains("README.md", toolEvt.ToolCall!.ArgumentsJson);

        // BuildPayload harus me-replay thinking block + signature pada pesan assistant dengan ToolCalls
        var req = new AiChatRequest
        {
            ModelId = "claude-sonnet-4-5",
            Messages =
            [
                new AiMessage { Role = "user", Content = "Check file" },
                new AiMessage
                {
                    Role = "assistant",
                    ThinkingContent = "Need to inspect",
                    ThinkingSignature = "sig_abc123",
                    ToolCalls = [new AiToolCall { Id = "toolu_1", Name = "read_file", ArgumentsJson = "{\"path\":\"README.md\"}" }]
                },
                new AiMessage
                {
                    Role = "tool",
                    ToolResult = new AiToolResult { ToolCallId = "toolu_1", ToolName = "read_file", Content = "ok" }
                }
            ]
        };
        var payload = AnthropicClient.BuildPayload(req);
        var assistantContent = payload["messages"]![1]!["content"]!.AsArray();
        Assert.Equal("thinking", assistantContent[0]!["type"]!.GetValue<string>());
        Assert.Equal("sig_abc123", assistantContent[0]!["signature"]!.GetValue<string>());
    }

    // ==================== BUG-T24 ====================

    [Fact]
    public async Task ResilientHttpHandler_RespectsAllowRetryFalseOnPostAndPreservesOptions()
    {
        var customKey = new HttpRequestOptionsKey<string>("Test.Custom");
        string? seenCustom = null;

        var inner = new StubHttpMessageHandler((req, _, _) =>
        {
            req.Options.TryGetValue(customKey, out seenCustom);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
        });

        using var handler = new ResilientHttpHandler(inner);
        using var client = new HttpClient(handler);

        using var noRetryReq = new HttpRequestMessage(HttpMethod.Post, "https://example.test/mcp")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        noRetryReq.Options.Set(ResilientHttpHandler.AllowRetryKey, false);
        noRetryReq.Options.Set(customKey, "preserved");

        using var resp = await client.SendAsync(noRetryReq);
        Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);
        Assert.Equal(1, inner.CallCount);
        Assert.Equal("preserved", seenCustom);
    }

    // ==================== BUG-T25 & BUG-T29 ====================

    [Fact]
    public void CopilotAcpClient_FindOption_DoesNotEscalateAllowOnceToAllowAlways()
    {
        using var doc = JsonDocument.Parse("""
            [
              { "optionId": "opt_always", "kind": "allow_always" }
            ]
            """);
        var onceId = CopilotAcpClient.SelectOptionId(doc.RootElement, ToolApprovalDecision.Approve);
        Assert.Null(onceId);

        var sessionId = CopilotAcpClient.SelectOptionId(doc.RootElement, ToolApprovalDecision.ApproveSession);
        Assert.Equal("opt_always", sessionId);
    }

    [Fact]
    public void CopilotAcpClient_BuildMcpServersPayload_SkipsRestrictedWithoutBridgeAndRoutesWithBridge()
    {
        var plugin = new McpPluginConfig
        {
            Name = "restricted-mcp",
            Enabled = true,
            Transport = McpTransport.Stdio,
            Command = "node",
            Arguments = "server.js",
            WriteDeleteGroupDefault = ConnectorActionPermission.Ask
        };

        var directPayload = CopilotAcpClient.BuildMcpServersPayload([plugin]);
        Assert.Empty(directPayload);

        var bridgeEntry = new JsonObject { ["name"] = "kryondesk-connectors" };
        var bridgedPayload = CopilotAcpClient.BuildMcpServersPayload([plugin], bridgeEntry);
        Assert.Single(bridgedPayload);
        Assert.Equal("kryondesk-connectors", bridgedPayload[0]!["name"]!.GetValue<string>());
    }

    // ==================== BUG-T31 & BUG-T32 ====================

    [Fact]
    public async Task McpClientService_DiscoverHttpAsync_ReportsJsonRpcErrorInsteadOfZeroTools()
    {
        var inner = new StubHttpMessageHandler((req, _, _) =>
        {
            var body = """{"jsonrpc":"2.0","id":1,"error":{"code":-32001,"message":"Unauthorized"}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        });

        using var http = new HttpClient(inner);
        var tempPaths = new PortablePaths(Path.Combine(Path.GetTempPath(), $"kryon-mcp-{Guid.NewGuid():N}"));
        using var mcp = new McpClientService(http, new AppLogService(tempPaths, new SecretRedactor()));
        var plugin = new McpPluginConfig
        {
            Id = "p-err",
            Name = "ErrPlugin",
            Enabled = true,
            Transport = McpTransport.Http,
            EndpointUrl = "https://example.test/mcp"
        };

        var (ok, tools, status) = await mcp.DiscoverToolsAsync(plugin);
        Assert.False(ok);
        Assert.Empty(tools);
        Assert.Contains("Unauthorized", status);
    }

    [Fact]
    public void McpClientService_MatchesJsonRpcId_SupportsStringAndInt()
    {
        Assert.True(McpClientService.MatchesJsonRpcId(JsonValue.Create(2), 2));
        Assert.True(McpClientService.MatchesJsonRpcId(JsonValue.Create("2"), 2));
        Assert.False(McpClientService.MatchesJsonRpcId(JsonValue.Create("abc"), 2));
    }

    // ==================== BUG-T33 & BUG-T34 ====================

    [Fact]
    public void SecretRedactor_ReplaceRegisteredAndFallbackPatterns_RedactUrlEncodedAndCommonHeaders()
    {
        var redactor = new SecretRedactor();
        const string rawSecret = "my+super/secret=value123456";
        redactor.ReplaceRegistered([rawSecret]);

        var encoded = Uri.EscapeDataString(rawSecret);
        var input = $"raw={rawSecret} enc={encoded} x-api-key: sk_live_1234567890abcdef x-goog-api-key: AIzaTest1234567890 tok=ya29.a0AfH6SMBX1234567890";
        var redacted = redactor.Redact(input);

        Assert.DoesNotContain(rawSecret, redacted);
        Assert.DoesNotContain(encoded, redacted);
        Assert.DoesNotContain("sk_live_1234567890abcdef", redacted);
        Assert.DoesNotContain("AIzaTest1234567890", redacted);
        Assert.DoesNotContain("ya29.a0AfH6SMBX1234567890", redacted);

        // ReplaceRegistered harus mengganti secret lama secara atomik
        redactor.ReplaceRegistered(["another_secret_token_987654"]);
        Assert.Contains(rawSecret, redactor.Redact(rawSecret));
    }

    // ==================== BUG-T35 ====================

    [Fact]
    public void GoogleOAuthSupport_RejectsCrlfHeaderAndInvalidMimeType()
    {
        Assert.Throws<ArgumentException>(() =>
            GoogleOAuthSupport.ValidateHeaderSafe("victim@example.com\r\nBcc: evil@example.com", "to"));
        Assert.False(GoogleOAuthSupport.IsValidMimeType("text/plain\r\nX-Injected: 1"));
        Assert.True(GoogleOAuthSupport.IsValidMimeType("application/pdf"));
        Assert.Contains("=?UTF-8?B?", GoogleOAuthSupport.EncodeRfc2047IfNeeded("Halo 世界"));
    }

    // ==================== BUG-T36 ====================

    [Fact]
    public void ImageAttachmentHelper_ResolveAttachmentPath_BlocksOutsideDirectoryAndTraversal()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), $"kryon-img-{Guid.NewGuid():N}");
        var attachmentsDir = Path.Combine(dataDir, "attachments");
        Directory.CreateDirectory(attachmentsDir);
        try
        {
            var validFile = Path.Combine(attachmentsDir, "sample.png");
            File.WriteAllBytes(validFile, [1, 2, 3]);

            Assert.Equal(Path.GetFullPath(validFile), ImageAttachmentHelper.ResolveAttachmentPath("attachments/sample.png", dataDir));
            Assert.Equal(string.Empty, ImageAttachmentHelper.ResolveAttachmentPath("../../secret.txt", dataDir));
            Assert.Equal(string.Empty, ImageAttachmentHelper.ResolveAttachmentPath(@"C:\Windows\System32\drivers\etc\hosts", dataDir));
        }
        finally
        {
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    // ==================== BUG-T37 ====================

    [Fact]
    public void JsonFileStore_BacksUpCorruptJsonInsteadOfSilentlyDropping()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-json-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "config.json");
            File.WriteAllText(path, "{ broken json !!!");

            var loaded = JsonFileStore.LoadOrDefault(path, () => new List<string> { "default" });
            Assert.Equal(["default"], loaded);
            Assert.Contains(Directory.EnumerateFiles(dir), f => Path.GetFileName(f).StartsWith("config.json.corrupt"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ==================== BUG-T38 ====================

    [Fact]
    public async Task AutomationSchedulerService_SurvivesHandlerExceptionAndPreventsOverlap()
    {
        var task = new AutomationTask
        {
            Id = "auto-1",
            Name = "Test",
            Enabled = true,
            IntervalMinutes = 1,
            LastRunAt = DateTimeOffset.UtcNow.AddMinutes(-5)
        };

        var errors = 0;
        using var scheduler = new AutomationSchedulerService(
            () => [task],
            (_, _) => throw new InvalidOperationException("boom"),
            onError: (_, _) => Interlocked.Increment(ref errors));

        scheduler.Start();
        await scheduler.ExecuteTaskIsolatedAsync(task, task.Id, CancellationToken.None);
        Assert.Equal(1, errors);
        Assert.False(scheduler.IsTaskInFlight(task.Id));
        scheduler.Dispose();
        scheduler.Dispose(); // Double dispose harus aman
    }

    // ==================== BUG-T42 ====================

    [Fact]
    public void GitHubUpdateService_ValidatesHttpsAllowlistAndPreReleaseSemVer()
    {
        Assert.True(GitHubUpdateService.IsAllowedGitHubDownloadUrl("https://github.com/aozora-kenzu/KryonDesk/releases/download/v2.2.0/KryonDesk.exe"));
        Assert.False(GitHubUpdateService.IsAllowedGitHubDownloadUrl("http://github.com/aozora-kenzu/KryonDesk/releases/download/v2.2.0/KryonDesk.exe"));
        Assert.False(GitHubUpdateService.IsAllowedGitHubDownloadUrl("https://evil.example.com/KryonDesk.exe"));

        Assert.True(GitHubUpdateService.CompareSemVer("2.2.0", "2.2.0-beta.1") > 0);
        Assert.True(GitHubUpdateService.CompareSemVer("2.2.0-beta.2", "2.2.0-beta.1") > 0);
        Assert.True(GitHubUpdateService.CompareSemVer("2.2.0-alpha", "2.2.0-beta") < 0);
        Assert.Equal(0, GitHubUpdateService.CompareSemVer("2.2.0-rc.1", "2.2.0-rc.1"));
    }
}
