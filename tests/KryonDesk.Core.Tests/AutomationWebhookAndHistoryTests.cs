using System.Net;
using KryonDesk.Core.Automations;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class AutomationWebhookAndHistoryTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }

    [Theory]
    [InlineData("https://example.com/hook", true)]
    [InlineData("https://discord.com/api/webhooks/123/abc", true)]
    [InlineData("http://example.com/hook", false)]
    [InlineData("", false)]
    [InlineData("not-a-url", false)]
    public void ValidateHttpsWebhookUrl_EnforcesHttps(string url, bool expectedValid)
    {
        var ok = ExternalWebhookNotifier.ValidateHttpsWebhookUrl(url, out _, out _);
        Assert.Equal(expectedValid, ok);
    }

    [Theory]
    [InlineData("123456:ABC-def_789", "-100123456", true)]
    [InlineData("", "-100123456", false)]
    [InlineData("no-colon-token", "-100123456", false)]
    [InlineData("123:bad/token", "-100123456", false)]
    [InlineData("123:good", "   ", false)]
    public void ValidateTelegramConfig_ValidatesFormat(string token, string chatId, bool expectedValid)
    {
        var ok = ExternalWebhookNotifier.ValidateTelegramConfig(token, chatId, out _);
        Assert.Equal(expectedValid, ok);
    }

    [Fact]
    public async Task SendAsync_TelegramDiscordCustomAndFailureOnly_WorkCorrectly()
    {
        Uri? capturedUri = null;
        string? capturedBody = null;
        var nextStatus = HttpStatusCode.OK;

        using var http = new HttpClient(new StubHttpHandler(async req =>
        {
            capturedUri = req.RequestUri;
            capturedBody = req.Content is null ? null : await req.Content.ReadAsStringAsync();
            return new HttpResponseMessage(nextStatus);
        }));

        var okLog = new AutomationRunLog
        {
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-2),
            FinishedAt = DateTimeOffset.UtcNow,
            Succeeded = true,
            Summary = "All checks green"
        };
        var failLog = new AutomationRunLog
        {
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
            FinishedAt = DateTimeOffset.UtcNow,
            Succeeded = false,
            Summary = "Build failed"
        };

        var tgTask = new AutomationTask
        {
            Name = "Nightly Audit",
            NotificationKind = AutomationNotificationKind.Telegram,
            TelegramBotToken = "999999:SECRET_TOKEN_XYZ",
            TelegramChatId = "-100555"
        };
        var (tgSent, tgStatus) = await ExternalWebhookNotifier.SendAsync(http, tgTask, okLog);
        Assert.True(tgSent);
        Assert.Equal("Sent via Telegram", tgStatus);
        Assert.Contains("api.telegram.org/bot999999:SECRET_TOKEN_XYZ/sendMessage", capturedUri?.AbsoluteUri);
        Assert.Contains("\"-100555\"", capturedBody);

        var discordTask = new AutomationTask
        {
            Name = "PR Watcher",
            NotificationKind = AutomationNotificationKind.Discord,
            WebhookUrl = "https://discord.com/api/webhooks/1/secret",
            NotifyOnFailureOnly = true
        };
        var (skipSent, skipStatus) = await ExternalWebhookNotifier.SendAsync(http, discordTask, okLog);
        Assert.False(skipSent);
        Assert.Contains("Skipped", skipStatus);

        var (dSent, dStatus) = await ExternalWebhookNotifier.SendAsync(http, discordTask, failLog);
        Assert.True(dSent);
        Assert.Equal("Sent via Discord", dStatus);
        Assert.Contains("\"embeds\"", capturedBody);

        var customTask = new AutomationTask
        {
            Name = "Deploy Check",
            NotificationKind = AutomationNotificationKind.CustomWebhook,
            WebhookUrl = "https://hooks.example.com/kryon"
        };
        var (cSent, cStatus) = await ExternalWebhookNotifier.SendAsync(http, customTask, okLog);
        Assert.True(cSent);
        Assert.Equal("Sent via Webhook", cStatus);
        Assert.Contains("\"source\":\"KryonDesk\"", capturedBody);

        nextStatus = HttpStatusCode.InternalServerError;
        var (errSent, errStatus) = await ExternalWebhookNotifier.SendAsync(http, tgTask, failLog);
        Assert.False(errSent);
        Assert.Equal("Delivery failed: HTTP 500", errStatus);
        Assert.DoesNotContain("SECRET_TOKEN_XYZ", errStatus);
    }

    [Fact]
    public void WorkspaceStore_EncryptsAndRedactsAutomationSecrets()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"kryon-auto-sec-{Guid.NewGuid():N}");
        try
        {
            var paths = new PortablePaths(tempRoot);
            var redactor = new SecretRedactor();
            var store = new WorkspaceStore(paths, redactor);

            const string rawUrl = "https://discord.com/api/webhooks/12345/SuperSecretWebhookToken";
            const string rawBot = "777888:SuperSecretTelegramBotToken";

            var list = new List<AutomationTask>
            {
                new()
                {
                    Name = "Encrypted Task",
                    NotificationKind = AutomationNotificationKind.Telegram,
                    WebhookUrl = rawUrl,
                    TelegramBotToken = rawBot,
                    TelegramChatId = "-1001"
                }
            };

            store.SaveAutomations(list);

            // Caller in-memory tetap plaintext
            Assert.Equal(rawUrl, list[0].WebhookUrl);
            Assert.Equal(rawBot, list[0].TelegramBotToken);

            // File di disk terenkripsi DPAPI
            var rawJson = File.ReadAllText(paths.AutomationsFile);
            Assert.DoesNotContain(rawUrl, rawJson);
            Assert.DoesNotContain(rawBot, rawJson);
            Assert.Contains("dpapi:", rawJson);

            // Redactor langsung menyamarkan secret
            var redacted = redactor.Redact($"url={rawUrl} bot={rawBot}");
            Assert.DoesNotContain(rawUrl, redacted);
            Assert.DoesNotContain(rawBot, redacted);

            // Load mengembalikan nilai terdekripsi
            var loaded = store.LoadAutomations();
            Assert.Single(loaded);
            Assert.Equal(rawUrl, loaded[0].WebhookUrl);
            Assert.Equal(rawBot, loaded[0].TelegramBotToken);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
