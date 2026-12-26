using System.Net;
using System.Text;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Automations;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class AdvancedLibrariesTests : IDisposable
{
    private readonly string _tempDir;

    public AdvancedLibrariesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kryondesk-adv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { SqliteConnection.ClearAllPools(); } catch { }
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void UnifiedDiffBuilder_DiffPlex_HandlesLargeFileAndWordLevelSpans()
    {
        var oldLines = Enumerable.Range(1, 1000).Select(i => $"var line{i} = {i};").ToList();
        var newLines = new List<string>(oldLines);
        newLines[10] = "var line11 = 999;";
        newLines[750] = "var line751 = 12345;";

        var diff = UnifiedDiffBuilder.Build(
            "src/Big.cs",
            "/tmp/src/Big.cs",
            string.Join('\n', oldLines),
            string.Join('\n', newLines),
            isNewFile: false);

        Assert.Equal(2, diff.AddedLines);
        Assert.Equal(2, diff.RemovedLines);
        Assert.Contains("+var line11 = 999;", diff.UnifiedDiff);
        Assert.Contains("+var line751 = 12345;", diff.UnifiedDiff);

        var rich = UnifiedDiffBuilder.BuildRichDiffLines(diff);
        var delLine = rich.First(l => l.Prefix == "-" && l.Text.Contains("line11"));
        var insLine = rich.First(l => l.Prefix == "+" && l.Text.Contains("line11"));

        Assert.Contains(delLine.Spans, s => s.IsEmphasized && s.Text == "11");
        Assert.Contains(insLine.Spans, s => s.IsEmphasized && s.Text == "999");
    }

    [Fact]
    public async Task ResilientHttpHandler_Retries429And503WithPostBodyIntact_AndSkips400()
    {
        var calls = 0;
        var seenBodies = new List<string>();

        var fake = new StubHandler(async (req, ct) =>
        {
            calls++;
            var body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : string.Empty;
            seenBodies.Add(body);

            if (calls == 1)
            {
                var r429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r429.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(10));
                return r429;
            }
            if (calls == 2)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        using var handler = new ResilientHttpHandler(fake, maxRetryAttempts: 3, baseDelay: TimeSpan.FromMilliseconds(5));
        using var client = new HttpClient(handler);
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://example.test/chat")
        {
            Content = new StringContent("{\"prompt\":\"hello\"}", Encoding.UTF8, "application/json")
        };
        // Opt-in eksplisit untuk retry POST pada status pre-eksekusi (429/503)
        req.Options.Set(ResilientHttpHandler.AllowRetryKey, true);

        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(3, calls);
        Assert.All(seenBodies, b => Assert.Equal("{\"prompt\":\"hello\"}", b));

        // 400 Bad Request tidak boleh di-retry
        calls = 0;
        var badFake = new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        });
        using var badHandler = new ResilientHttpHandler(badFake, maxRetryAttempts: 3, baseDelay: TimeSpan.FromMilliseconds(5));
        using var badClient = new HttpClient(badHandler);
        using var badResp = await badClient.GetAsync("https://example.test/bad");
        Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void TokenCounterService_CountsTextAndImagesAccurately()
    {
        Assert.True(TokenCounterService.IsUsingAccurateTokenizer);
        var count = TokenCounterService.CountTokens("Hello KryonDesk, count these tokens accurately!");
        Assert.InRange(count, 5, 25);

        var conv = new ConversationRecord
        {
            Messages =
            [
                new ChatMessage
                {
                    Role = "user",
                    Content = "Inspect this UI screenshot",
                    Attachments =
                    [
                        new ContextAttachment { Kind = AttachmentKind.Image, Label = "screen.png", Path = "attachments/screen.png" }
                    ]
                }
            ]
        };

        var total = TokenCounterService.CountConversationTokens(conv, "Follow-up question");
        Assert.True(total > TokenCounterService.TokensPerImageEstimate);
    }

    [Fact]
    public void AutomationSchedulerService_SupportsCronAndValidatesExpression()
    {
        Assert.True(AutomationSchedulerService.TryParseCron("0 9 * * 1-5", out var cron, out var err));
        Assert.NotNull(cron);
        Assert.Null(err);
        Assert.False(AutomationSchedulerService.TryParseCron("invalid cron", out _, out var badErr));
        Assert.NotNull(badErr);

        var mondayBefore = new DateTimeOffset(2026, 12, 21, 8, 59, 0, TimeSpan.Zero); // Senin 08:59 UTC
        var mondayAfter = new DateTimeOffset(2026, 12, 21, 9, 0, 30, TimeSpan.Zero); // Senin 09:00:30 UTC

        var task = new AutomationTask
        {
            Enabled = true,
            Prompt = "Daily audit",
            CronExpression = "0 9 * * 1-5",
            LastRunAt = mondayBefore
        };

        Assert.False(AutomationSchedulerService.IsDue(task, mondayBefore, TimeZoneInfo.Utc));
        Assert.True(AutomationSchedulerService.IsDue(task, mondayAfter, TimeZoneInfo.Utc));
    }

    [Fact]
    public void ConversationSearchIndex_IndexesSearchesUpdatesAndDeletesSafely()
    {
        var dbPath = Path.Combine(_tempDir, "search-index.db");
        using var index = new ConversationSearchIndex(dbPath);
        Assert.True(index.IsAvailable);

        var conv1 = new ConversationRecord
        {
            Id = "conv-1",
            Title = "Audit Auth Middleware",
            Messages = [new ChatMessage { Role = "user", Content = "Check JWT refresh token rotation & DPAPI storage" }]
        };
        var conv2 = new ConversationRecord
        {
            Id = "conv-2",
            Title = "CSS Layout Tweak",
            Messages = [new ChatMessage { Role = "user", Content = "Fix sidebar scrollbar overflow" }]
        };

        index.SyncAll([conv1, conv2]);

        var hits = index.SearchIds("JWT refresh & DPAPI!");
        Assert.Single(hits);
        Assert.Equal("conv-1", hits[0]);

        var titleHits = index.SearchIds("Audit");
        Assert.Single(titleHits);
        Assert.Equal("conv-1", titleHits[0]);

        conv2.Messages.Add(new ChatMessage { Role = "assistant", Content = "Added DPAPI note" });
        index.Upsert(conv2);
        Assert.Equal(2, index.SearchIds("DPAPI").Count);

        index.Delete("conv-1");
        Assert.Single(index.SearchIds("DPAPI"));
        Assert.Equal("conv-2", index.SearchIds("DPAPI")[0]);
    }

    [Fact]
    public async Task SshSessionPool_FallsBackGracefullyWhenKeyMissing()
    {
        using var pool = new SshSessionPool();
        var host = new SshHostConfig
        {
            Host = "127.0.0.1",
            Port = 22,
            Username = "nobody",
            IdentityFile = Path.Combine(_tempDir, "does-not-exist-key")
        };

        var (handled, _, _, _) = await pool.TryRunCommandAsync(host, "echo hi");
        Assert.False(handled);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }
}
