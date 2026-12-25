using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Agy;
using KryonDesk.Core.Automations;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Copilot;
using KryonDesk.Core.Markdown;
using KryonDesk.Core.Mcp;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class MediumPriorityBugFixesTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            Requests.Add(request);
            return handler(request, CallCount, cancellationToken);
        }
    }

    // ==================== BUG-S15 & BUG-S21 ====================

    [Fact]
    public void WorkspaceTools_RejectsReservedDeviceNamesAndNtfsAds()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-s15-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            Assert.False(WorkspaceTools.TryResolveWithinWorkspace(dir, "CON", out _, out _));
            Assert.False(WorkspaceTools.TryResolveWithinWorkspace(dir, "NUL.txt", out _, out _));
            Assert.False(WorkspaceTools.TryResolveWithinWorkspace(dir, "sub/COM1.log", out _, out _));
            Assert.False(WorkspaceTools.TryResolveWithinWorkspace(dir, "notes.txt:secretstream", out _, out _));
            Assert.True(WorkspaceTools.TryResolveWithinWorkspace(dir, "notes.txt", out var full, out _));
            Assert.EndsWith("notes.txt", full, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task WorkspaceTools_EditFile_RejectsAmbiguousTargetUnlessReplaceAll()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-s21-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var filePath = Path.Combine(dir, "sample.txt");
            await File.WriteAllTextAsync(filePath, "alpha\nbeta\nalpha\n");

            using var tools = new WorkspaceTools(new SecretRedactor());
            var ambiguousRes = await tools.ExecuteAsync(
                "edit_file",
                """{"path":"sample.txt","target":"alpha","replacement":"gamma"}""",
                dir,
                HostMode.Local,
                sshHost: null,
                CancellationToken.None);
            Assert.True(ambiguousRes.IsError);
            Assert.Equal("alpha\nbeta\nalpha\n", await File.ReadAllTextAsync(filePath));

            var replaceAllRes = await tools.ExecuteAsync(
                "edit_file",
                """{"path":"sample.txt","target":"alpha","replacement":"gamma","replace_all":true}""",
                dir,
                HostMode.Local,
                sshHost: null,
                CancellationToken.None);
            Assert.False(replaceAllRes.IsError);
            Assert.Equal("gamma\nbeta\ngamma\n", await File.ReadAllTextAsync(filePath));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ==================== BUG-S16 & BUG-S17 ====================

    [Fact]
    public void MarkdownParser_DeeplyNestedBlockquotes_DoesNotStackOverflow()
    {
        var deepQuote = string.Concat(Enumerable.Repeat("> ", 150)) + "deep text";
        var blocks = MarkdownParser.ParseBlocks(deepQuote);
        Assert.NotNull(blocks);
        Assert.NotEmpty(blocks);
    }

    [Fact]
    public void DiagramSvgRenderer_HandlesChainedEdgesAndInfinityAndControlChars()
    {
        const string flowchart = """
            flowchart LR
                A --> B --> C
            """;
        Assert.True(DiagramSvgRenderer.TryRenderMermaidToSvg(flowchart, out var svg, out var err), err);
        Assert.Contains("A", svg);
        Assert.Contains("B", svg);
        Assert.Contains("C", svg);

        const string extremePie = """
            pie title Test
                "Huge\u0007" : 1e309
                "Normal" : 10
            """;
        Assert.True(DiagramSvgRenderer.TryRenderMermaidToSvg(extremePie, out var pieSvg, out _));
        Assert.DoesNotContain("NaN", pieSvg, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Infinity", pieSvg, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain('\u0007', pieSvg);
    }

    // ==================== BUG-S18 ====================

    [Fact]
    public void WorkspaceDiffTracker_UpsertDiff_PreservesEmptyBeforeContentOfPreExistingFile()
    {
        var list = new List<FileDiffRecord>();
        var first = new FileDiffRecord
        {
            RelativePath = "empty.txt",
            BeforeContent = string.Empty,
            AfterContent = "line 1",
            IsNewFile = false
        };
        var second = new FileDiffRecord
        {
            RelativePath = "empty.txt",
            BeforeContent = "line 1",
            AfterContent = "line 1\nline 2",
            IsNewFile = true
        };

        WorkspaceDiffTracker.UpsertDiff(list, first);
        var merged = WorkspaceDiffTracker.UpsertDiff(list, second);

        Assert.Single(list);
        Assert.Equal(string.Empty, merged.BeforeContent);
        Assert.Equal("line 1\nline 2", merged.AfterContent);
        Assert.False(merged.IsNewFile);
    }

    // ==================== BUG-S19 ====================

    [Fact]
    public void ComposerListHelper_HandleShiftEnter_AtCaretZeroWithLeadingNewline_DoesNotThrow()
    {
        var (handled, newText, newCaret) = ComposerListHelper.HandleShiftEnter("\nfoo", 0);
        Assert.False(handled);
        Assert.Equal("\nfoo", newText);
        Assert.Equal(0, newCaret);
    }

    // ==================== BUG-S20 ====================

    [Fact]
    public void AcpSubagentOutputFilter_SelfClosingTag_DoesNotSuppressRemainingText()
    {
        var filter = new AcpSubagentOutputFilter();
        var emitted = filter.ProcessDelta("Before <final_answer /> After") + filter.Flush();
        Assert.Contains("Before", emitted);
        Assert.Contains("After", emitted);
        Assert.DoesNotContain("final_answer", emitted, StringComparison.OrdinalIgnoreCase);
    }

    // ==================== BUG-S23, S24, S25 ====================

    [Fact]
    public async Task Providers_CustomHeadersDeduplicated_AndThinkingEffortMaxMapped()
    {
        var handler = new StubHttpHandler((req, _, _) =>
        {
            var body = """data: {"choices":[{"delta":{"content":"ok"}}]}""" + "\n\ndata: [DONE]\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
            });
        });

        using var http = new HttpClient(handler);
        var openAi = new OpenAiCompatibleClient(http);
        var provider = new ProviderConfig
        {
            Id = "gh",
            Name = "GitHub Models",
            Kind = ProviderKind.GitHubModels,
            BaseUrl = "https://models.inference.ai.azure.com",
            CustomHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer override" }
        };

        var req = new AiChatRequest
        {
            ModelId = "gpt-5",
            ThinkingEffort = ThinkingEffort.Max,
            Messages = [new AiMessage { Role = "user", Content = "hi" }]
        };

        await foreach (var _ in openAi.StreamChatAsync(provider, "orig-key", req)) { }
        var sentReq = Assert.Single(handler.Requests);
        Assert.Single(sentReq.Headers.GetValues("Authorization"));
        Assert.Equal("Bearer override", sentReq.Headers.GetValues("Authorization").Single());
        Assert.DoesNotContain(sentReq.Headers.Accept, a => a.MediaType == "application/vnd.github+json");

        // Anthropic ThinkingEffort.Max -> budget 32768 and max_tokens > budget
        var antPayload = AnthropicClient.BuildPayload(new AiChatRequest
        {
            ModelId = "claude-sonnet-4-5",
            ThinkingEffort = ThinkingEffort.Max,
            MaxTokens = 4096,
            Messages = [new AiMessage { Role = "user", Content = "think" }]
        });
        var budget = antPayload["thinking"]!["budget_tokens"]!.GetValue<int>();
        Assert.True(budget >= 32768);
        Assert.True(antPayload["max_tokens"]!.GetValue<int>() > budget);

        // Gemini ThinkingEffort.Max -> budget 24576
        var gemPayload = GeminiClient.BuildPayload(new AiChatRequest
        {
            ModelId = "gemini-2.5-pro",
            ThinkingEffort = ThinkingEffort.Max,
            Messages = [new AiMessage { Role = "user", Content = "think" }]
        });
        Assert.True(gemPayload["generationConfig"]!["thinkingConfig"]!["thinkingBudget"]!.GetValue<int>() >= 24576);
    }

    [Fact]
    public async Task GeminiClient_FetchModelsAsync_FollowsNextPageTokenAndNormalizesV1Beta()
    {
        var handler = new StubHttpHandler((req, call, _) =>
        {
            var json = call == 1
                ? """{"models":[{"name":"models/gemini-a","supportedGenerationMethods":["generateContent"]}],"nextPageToken":"page2"}"""
                : """{"models":[{"name":"models/gemini-b","supportedGenerationMethods":["generateContent"]}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        });

        using var http = new HttpClient(handler);
        var gemini = new GeminiClient(http);
        var provider = new ProviderConfig
        {
            Id = "gem",
            Name = "Gemini",
            Kind = ProviderKind.Gemini,
            BaseUrl = "https://generativelanguage.googleapis.com/v1beta"
        };

        var models = await gemini.FetchModelsAsync(provider, "test-key");
        Assert.Equal(2, handler.CallCount);
        Assert.DoesNotContain("/v1beta/v1beta", handler.Requests[0].RequestUri!.ToString());
        Assert.Contains("pageToken=page2", handler.Requests[1].RequestUri!.ToString());
        Assert.Contains(models, m => m.Id == "gemini-a");
        Assert.Contains(models, m => m.Id == "gemini-b");
    }

    // ==================== BUG-S26, S27, S28 ====================

    [Fact]
    public void AgyCliBinaryService_ParseLoginStatusOutput_RejectsEmptyAndExpired()
    {
        Assert.False(AgyCliBinaryService.ParseLoginStatusOutput(0, string.Empty).IsAuthenticated);
        Assert.False(AgyCliBinaryService.ParseLoginStatusOutput(0, "Session expired").IsAuthenticated);
        Assert.False(AgyCliBinaryService.ParseLoginStatusOutput(0, "Login required to continue").IsAuthenticated);
        Assert.True(AgyCliBinaryService.ParseLoginStatusOutput(0, "Signed in as user@example.com").IsAuthenticated);
    }

    [Fact]
    public void CopilotAcpClient_ParseSessionUpdate_IgnoresNullRawInput()
    {
        using var doc = JsonDocument.Parse("""
            {
              "update": {
                "sessionUpdate": "tool_call_update",
                "toolCallId": "tc1",
                "title": "edit",
                "status": "completed",
                "rawInput": null,
                "rawOutput": null
              }
            }
            """);
        var parsed = CopilotAcpClient.ParseSessionUpdate(doc.RootElement);
        Assert.NotEqual("null", parsed.ToolDetails);
        Assert.NotEqual("null", parsed.ToolOutput);
    }

    [Fact]
    public void CopilotQuotaService_ParseInternalUserJson_ComputesPercentFromEntitlementAndCreditsUsed()
    {
        const string json = """
            {
              "login": "tester",
              "copilot_plan": "pro",
              "quota_snapshots": {
                "premium_interactions": {
                  "entitlement": 200,
                  "credits_used": 50
                }
              }
            }
            """;
        var info = CopilotQuotaService.ParseInternalUserJson(json);
        Assert.NotNull(info);
        Assert.True(info!.HasQuota);
        Assert.Equal(25.0, info.CreditsProgressValue, 1);
    }

    // ==================== BUG-S30 ====================

    [Fact]
    public async Task McpClientService_CallToolAsync_RejectsInvalidJsonArgs()
    {
        using var http = new HttpClient(new StubHttpHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var paths = new PortablePaths(Path.Combine(Path.GetTempPath(), $"kryon-s30-{Guid.NewGuid():N}"));
        using var mcp = new McpClientService(http, new AppLogService(paths, new SecretRedactor()));
        var plugin = new McpPluginConfig
        {
            Id = "p-s30",
            Name = "HttpPlugin",
            Enabled = true,
            Transport = McpTransport.Http,
            EndpointUrl = "https://example.test/mcp"
        };

        var (isErr, output) = await mcp.CallToolAsync(plugin, "echo", "{ invalid json ");
        Assert.True(isErr);
        Assert.Contains("Invalid JSON", output, StringComparison.OrdinalIgnoreCase);
    }

    // ==================== BUG-S31 ====================

    [Fact]
    public async Task ConnectorApprovalPipe_RejectsWrongOrMissingTokenAndAcceptsValidToken()
    {
        var calls = 0;
        await using var server = new ConnectorApprovalPipeServer((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(true);
        });

        var req = new ConnectorApprovalRequest("github", "GitHub", "create_issue", "Create Issue", "{}");
        Assert.False(await ConnectorApprovalPipeClient.RequestApprovalAsync(server.PipeName, req, authToken: "wrong-token"));
        Assert.False(await ConnectorApprovalPipeClient.RequestApprovalAsync(server.PipeName, req, authToken: string.Empty));
        Assert.Equal(0, calls);

        Assert.True(await ConnectorApprovalPipeClient.RequestApprovalAsync(server.PipeName, req, authToken: server.AuthToken));
        Assert.Equal(1, calls);
    }

    // ==================== BUG-S33 & BUG-S34 ====================

    [Fact]
    public void ConversationSearchIndex_LazyInitDoesNotCreateDbUntilUsed()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-s34-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var dbPath = Path.Combine(dir, "search-index.db");
            using var index = new ConversationSearchIndex(dbPath);
            Assert.False(File.Exists(dbPath));

            Assert.True(index.IsAvailable);
            Assert.True(File.Exists(dbPath));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ==================== BUG-S36 & BUG-S37 ====================

    [Fact]
    public void PortablePaths_RejectsTraversalAndReservedNames_AndBmpMapsToBmp()
    {
        var paths = new PortablePaths(Path.Combine(Path.GetTempPath(), $"kryon-s36-{Guid.NewGuid():N}"));
        Assert.Throws<ArgumentException>(() => paths.GetConversationFile(".."));
        Assert.Throws<ArgumentException>(() => paths.GetConversationFile("CON"));
        Assert.Throws<ArgumentException>(() => paths.GetConversationFile("   "));
        Assert.Throws<ArgumentException>(() => paths.GetAgyAccountHomeDirectory(".."));
        Assert.Throws<ArgumentException>(() => paths.GetAgyAccountHomeDirectory("NUL"));
        Assert.Equal(".bmp", ImageAttachmentHelper.GetExtensionForMimeType("image/bmp"));
    }

    // ==================== BUG-S38 ====================

    [Fact]
    public async Task ConnectorMcpBridgeServer_NonStringMethodOrToolName_ReturnsJsonRpcErrorInsteadOfCrashing()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-s38-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var paths = new PortablePaths(dir);
            using var http = new HttpClient();
            using var store = new WorkspaceStore(paths, new SecretRedactor());
            var manager = new ConnectorManagerService(http, store);
            using var bridge = new ConnectorMcpBridgeServer(manager);

            var badMethod = await bridge.HandleMessageAsync("""{"jsonrpc":"2.0","id":1,"method":123}""");
            Assert.NotNull(badMethod?["error"]);

            var badTool = await bridge.HandleMessageAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":456}}""");
            Assert.NotNull(badTool?["error"]);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ==================== BUG-S39 ====================

    [Fact]
    public void WorkspaceStore_EncryptsMcpPluginEnvVarsAndRegistersSecrets()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-s39-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var paths = new PortablePaths(dir);
            var redactor = new SecretRedactor();
            using var store = new WorkspaceStore(paths, redactor);

            const string secretEnv = "mcp_super_secret_value_12345";
            var plugin = new McpPluginConfig
            {
                Id = "p1",
                Name = "SecureMCP",
                Enabled = true,
                EnvironmentVariables = new Dictionary<string, string> { ["API_TOKEN"] = secretEnv }
            };

            store.SavePlugins([plugin]);
            var rawJson = File.ReadAllText(paths.PluginsFile);
            Assert.DoesNotContain(secretEnv, rawJson);
            Assert.Contains("dpapi:", rawJson, StringComparison.OrdinalIgnoreCase);

            // Instance caller tetap plaintext & teredaksi di log
            Assert.Equal(secretEnv, plugin.EnvironmentVariables["API_TOKEN"]);
            Assert.DoesNotContain(secretEnv, redactor.Redact($"token={secretEnv}"));

            var loaded = store.LoadPlugins();
            Assert.Equal(secretEnv, loaded[0].EnvironmentVariables["API_TOKEN"]);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ==================== BUG-S40 & BUG-S41 ====================

    [Fact]
    public void SingleInstanceGuard_ReleaseForRestart_IsIdempotent()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-s40-{Guid.NewGuid():N}");
        var guard = new SingleInstanceGuard(dir);
        guard.StartListening();
        guard.ReleaseForRestart();
        guard.ReleaseForRestart();
        guard.Dispose();
    }

    [Fact]
    public void AutomationSchedulerService_GetNextOccurrenceUtc_MatchesIsDueForIntervalTasks()
    {
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var neverRun = new AutomationTask
        {
            Enabled = true,
            IntervalMinutes = 30,
            LastRunAt = null
        };
        Assert.Equal(now, AutomationSchedulerService.GetNextOccurrenceUtc(neverRun, now));

        var overdue = new AutomationTask
        {
            Enabled = true,
            IntervalMinutes = 30,
            LastRunAt = now.AddHours(-2)
        };
        Assert.Equal(now, AutomationSchedulerService.GetNextOccurrenceUtc(overdue, now));

        var upcoming = new AutomationTask
        {
            Enabled = true,
            IntervalMinutes = 30,
            LastRunAt = now.AddMinutes(-10)
        };
        Assert.Equal(now.AddMinutes(20), AutomationSchedulerService.GetNextOccurrenceUtc(upcoming, now));
    }
}
