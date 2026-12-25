using System.Text.Json;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Agy;
using KryonDesk.Core.Copilot;
using KryonDesk.Core.Markdown;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class LowPriorityBugFixesTests
{
    // ==================== BUG-R05 ====================

    [Fact]
    public void ModelDictionaries_PreserveOrdinalIgnoreCaseComparerAfterJsonRoundTrip()
    {
        var opts = JsonFileStore.DefaultOptions;

        var settings = JsonSerializer.Deserialize<AppSettings>(
            """{"modelEfforts":{"Claude-Sonnet":"High"}}""", opts)!;
        Assert.Equal(ThinkingEffort.High, settings.ModelEfforts["claude-sonnet"]);

        var connector = JsonSerializer.Deserialize<ConnectorConfig>(
            """{"encryptedSecrets":{"Access_Token":"abc"},"settings":{"BaseUrl":"https://x"},"actionOverrides":{"Create_Issue":"Ask"}}""", opts)!;
        Assert.Equal("abc", connector.EncryptedSecrets["access_token"]);
        Assert.Equal("https://x", connector.Settings["baseurl"]);
        Assert.Equal(ConnectorActionPermission.Ask, connector.ActionOverrides["create_issue"]);

        var plugin = JsonSerializer.Deserialize<McpPluginConfig>(
            """{"environmentVariables":{"API_KEY":"123"},"actionOverrides":{"Run_Tool":"Off"}}""", opts)!;
        Assert.Equal("123", plugin.EnvironmentVariables["api_key"]);
        Assert.Equal(ConnectorActionPermission.Off, plugin.ActionOverrides["run_tool"]);

        var provider = JsonSerializer.Deserialize<ProviderConfig>(
            """{"customHeaders":{"X-Custom-Auth":"Bearer tok"}}""", opts)!;
        Assert.Equal("Bearer tok", provider.CustomHeaders["x-custom-auth"]);
    }

    // ==================== BUG-R06 ====================

    [Fact]
    public void ProjectContextService_SeparatesMemoryFilesForSameFolderNameAndSupportsLegacyFallback()
    {
        var memDir = Path.Combine(Path.GetTempPath(), $"kryon-r06-{Guid.NewGuid():N}");
        Directory.CreateDirectory(memDir);
        try
        {
            ProjectContextService.AppendProjectMemory(memDir, "proj-1", "app", "Memory for project 1");
            ProjectContextService.AppendProjectMemory(memDir, "proj-2", "app", "Memory for project 2");

            var m1 = ProjectContextService.LoadProjectMemory(memDir, "proj-1", "app");
            var m2 = ProjectContextService.LoadProjectMemory(memDir, "proj-2", "app");

            Assert.Contains("Memory for project 1", m1);
            Assert.DoesNotContain("Memory for project 2", m1);
            Assert.Contains("Memory for project 2", m2);
            Assert.DoesNotContain("Memory for project 1", m2);

            // Fallback baca legacy {slug}.md
            var legacyPath = Path.Combine(memDir, "legacyproj.md");
            File.WriteAllText(legacyPath, "Legacy note");
            Assert.Contains("Legacy note", ProjectContextService.LoadProjectMemory(memDir, "proj-legacy", "legacyproj"));
            ProjectContextService.ClearProjectMemory(memDir, "proj-legacy", "legacyproj");
            Assert.False(File.Exists(legacyPath));
        }
        finally
        {
            try { Directory.Delete(memDir, true); } catch { }
        }
    }

    // ==================== BUG-R07 ====================

    [Theory]
    [InlineData("# Heading text")]
    [InlineData("- list item")]
    [InlineData("> quoted line")]
    [InlineData("---")]
    [InlineData("    indented code")]
    public void MarkdownParser_ParseInlines_NeverDropsNonParagraphBlocks(string input)
    {
        var inlines = MarkdownParser.ParseInlines(input);
        Assert.NotEmpty(inlines);
    }

    // ==================== BUG-R08 ====================

    [Fact]
    public async Task ProviderRouter_RecordUsage_IsThreadSafeWithoutLostUpdates()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-r08-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var paths = new PortablePaths(dir);
            var redactor = new SecretRedactor();
            var log = new AppLogService(paths, redactor);
            using var store = new WorkspaceStore(paths, redactor);
            using var http = new HttpClient();
            var router = new ProviderRouter(http, store, log);

            var provider = new ProviderConfig { Id = "p1", Name = "Test", Kind = ProviderKind.CustomOpenAi };
            const int iterations = 20;

            await Task.WhenAll(Enumerable.Range(0, iterations).Select(_ => Task.Run(() =>
            {
                router.RecordUsage(provider, null, "gpt-test", new TokenUsage
                {
                    InputTokens = 10,
                    OutputTokens = 5
                });
            })));

            var usage = store.LoadUsage();
            Assert.Equal(iterations, usage.TotalRequests);
            Assert.Equal(iterations * 15, usage.TotalTokens);
            Assert.Equal(iterations * 10, usage.Entries.Sum(e => e.InputTokens));
            Assert.Equal(iterations * 5, usage.Entries.Sum(e => e.OutputTokens));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ==================== BUG-R09 ====================

    [Fact]
    public void CopilotAcpClient_BuildServerArguments_MapsThinkingEffortMaxToXHigh()
    {
        var args = CopilotAcpClient.BuildServerArguments("gpt-5", ThinkingEffort.Max);
        Assert.Contains("--effort=xhigh", args);
    }

    // ==================== BUG-R10 ====================

    [Fact]
    public void AgyUsageService_TryExtractJsonDocument_SkipsNumericArrayLogPrefix()
    {
        const string noisyLog = "[2026] INFO starting... {\"command\":\"usage\",\"ok\":true}";
        using var doc = AgyUsageService.TryExtractJsonDocument(noisyLog);
        Assert.NotNull(doc);
        Assert.Equal(JsonValueKind.Object, doc!.RootElement.ValueKind);
        Assert.Equal("usage", doc.RootElement.GetProperty("command").GetString());
    }

    // ==================== BUG-R14 ====================

    [Fact]
    public void DpapiSecretStore_EncryptsPlaintextWithDpapiPrefixAndTryDecryptReportsFailure()
    {
        const string trickyPlaintext = "dpapi:not-actually-encrypted-secret";
        var encrypted = DpapiSecretStore.Encrypt(trickyPlaintext);
        Assert.NotEqual(trickyPlaintext, encrypted);
        Assert.StartsWith(DpapiSecretStore.Prefix, encrypted);

        // Idempoten untuk ciphertext DPAPI yang valid
        Assert.Equal(encrypted, DpapiSecretStore.Encrypt(encrypted));

        Assert.True(DpapiSecretStore.TryDecrypt(encrypted, out var roundTripped));
        Assert.Equal(trickyPlaintext, roundTripped);

        // Ciphertext rusak harus mengembalikan false
        Assert.False(DpapiSecretStore.TryDecrypt("dpapi:!!!corrupt-base64!!!", out var failedText));
        Assert.Equal(string.Empty, failedText);
    }

    // ==================== BUG-R15 ====================

    [Fact]
    public void AppLogService_IsolatesSubscriberExceptionsAndAllowsConcurrentFileRead()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-r15-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var paths = new PortablePaths(dir);
            var log = new AppLogService(paths, new SecretRedactor());
            var received = false;

            log.LogAdded += _ => throw new InvalidOperationException("subscriber crash");
            log.LogAdded += _ => received = true;

            log.Info("Test", "Hello log");
            Assert.True(received);

            var logFile = paths.GetDailyLogFile(DateTimeOffset.Now);
            using var reader = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            log.Info("Test", "While reader open");
            Assert.True(reader.Length > 0);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
