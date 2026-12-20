using System.Text.Json;
using KryonDesk.Core.Copilot;
using KryonDesk.Core.Models;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class CopilotCliAndQuotaTests
{
    [Fact]
    public void ParseInternalUserJson_ParsesSnapshotsCountsPlanAndReset()
    {
        const string json = """
            {
              "copilot_plan": "individual",
              "quota_reset_date_utc": "2027-01-01T00:00:00Z",
              "quota_snapshots": {
                "premium_interactions": {
                  "entitlement": 300,
                  "remaining": 258,
                  "credits_used": 41,
                  "unlimited": false
                },
                "completions": {
                  "unlimited": true
                }
              }
            }
            """;

        var info = CopilotQuotaService.ParseInternalUserJson(json);
        Assert.NotNull(info);
        Assert.Equal("Copilot Pro", info!.PlanLabel);
        Assert.True(info.HasQuota);
        Assert.Equal(14.0, info.CreditsPercentUsed!.Value, precision: 1);
        Assert.Equal(86.0, info.CreditsPercentRemaining!.Value, precision: 1);
        Assert.Equal("14% used", info.CreditsSummary);
        Assert.Contains("42 / 300 credits", info.CreditsCountSummary);
        Assert.Equal("Unlimited", info.InlineSummary);
        Assert.StartsWith("Resets ", info.ResetLabel);
    }

    [Fact]
    public void ParseInternalUserJson_HandlesUnlimitedAndLegacyQuotas()
    {
        const string unlimited = """{"copilot_plan":"business","quota_snapshots":{"chat":{"unlimited":true}}}""";
        var uInfo = CopilotQuotaService.ParseInternalUserJson(unlimited);
        Assert.NotNull(uInfo);
        Assert.True(uInfo!.IsUnlimited);
        Assert.Equal("Copilot Business", uInfo.PlanLabel);
        Assert.Equal("∞", uInfo.CreditsPercentText);

        const string legacy = """{"copilot_plan":"free","limited_user_quotas":{"chat":40,"completions":100},"monthly_quotas":{"chat":50,"completions":200}}""";
        var lInfo = CopilotQuotaService.ParseInternalUserJson(legacy);
        Assert.NotNull(lInfo);
        Assert.Equal("Copilot Free", lInfo!.PlanLabel);
        Assert.Equal(20.0, lInfo.CreditsPercentUsed!.Value, precision: 1);
        Assert.Equal(50.0, lInfo.InlinePercentUsed!.Value, precision: 1);
    }

    [Theory]
    [InlineData("Usage: 14% used this month", 14.0)]
    [InlineData("Premium requests: 12 / 50 premium requests", 24.0)]
    public void ParseCliUsageFallback_ExtractsPercentage(string raw, double expected)
    {
        var info = CopilotQuotaService.ParseCliUsageFallback(raw);
        Assert.NotNull(info.CreditsPercentUsed);
        Assert.Equal(expected, info.CreditsPercentUsed!.Value, precision: 1);
    }

    [Fact]
    public void ParseSha256FromSums_MatchesExactAssetFileName()
    {
        const string hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var sums = $"{hash}  copilot-win32-x64.zip\nffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff  copilot-linux-x64.tar.gz\n";
        Assert.Equal(hash, CopilotCliBinaryService.ParseSha256FromSums(sums, "copilot-win32-x64.zip"));
        Assert.Null(CopilotCliBinaryService.ParseSha256FromSums(sums, "missing.zip"));
    }

    [Theory]
    [InlineData("claude-sonnet-4", ThinkingEffort.ExtraHigh, "--effort=xhigh")]
    [InlineData("o4-mini", ThinkingEffort.High, "--effort=high")]
    [InlineData("gpt-4.1", ThinkingEffort.Standard, null)]
    public void BuildServerArguments_BuildsExpectedAcpArgs(string model, ThinkingEffort effort, string? expectedEffortArg)
    {
        var args = CopilotAcpClient.BuildServerArguments(model, effort);
        Assert.Contains("--acp", args);
        Assert.Contains("--stdio", args);
        Assert.Contains("--model", args);
        Assert.Contains(model, args);
        if (expectedEffortArg is null)
        {
            Assert.DoesNotContain(args, a => a.StartsWith("--effort=", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains(expectedEffortArg, args);
        }
    }

    [Fact]
    public void ParseNewSessionModels_And_ParseSessionUpdate_WorkCorrectly()
    {
        using var sessionDoc = JsonDocument.Parse("""{"sessionId":"s1","models":{"availableModels":[{"modelId":"claude-sonnet-4"},{"modelId":"gpt-4.1"}]}}""");
        var models = CopilotAcpClient.ParseNewSessionModels(sessionDoc.RootElement);
        Assert.Equal(["claude-sonnet-4", "gpt-4.1"], models);

        using var textDoc = JsonDocument.Parse("""{"update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Hello"}}}""");
        var t = CopilotAcpClient.ParseSessionUpdate(textDoc.RootElement);
        Assert.Equal("text", t.Kind);
        Assert.Equal("Hello", t.Text);

        using var thoughtDoc = JsonDocument.Parse("""{"update":{"sessionUpdate":"agent_thought_chunk","content":{"text":"Thinking..."}}}""");
        var th = CopilotAcpClient.ParseSessionUpdate(thoughtDoc.RootElement);
        Assert.Equal("thought", th.Kind);
        Assert.Equal("Thinking...", th.Text);

        using var toolDoc = JsonDocument.Parse("""{"update":{"sessionUpdate":"tool_call","toolCallId":"tc1","title":"Read file","kind":"read","status":"completed"}}""");
        var tc = CopilotAcpClient.ParseSessionUpdate(toolDoc.RootElement);
        Assert.Equal("tool", tc.Kind);
        Assert.Equal("tc1", tc.ToolId);
        Assert.Equal("Read file", tc.ToolTitle);
    }

    [Fact]
    public void ParseNewSessionModels_SupportsIdsCurrentAndConfigOptions()
    {
        const string json = """
            {
              "sessionId": "s2",
              "models": {
                "currentModelId": "gpt-4.1",
                "availableModels": [
                  { "id": "gpt-4o" },
                  { "modelId": "claude-sonnet-4.5" }
                ]
              },
              "configOptions": [
                {
                  "category": "model",
                  "id": "model",
                  "options": [
                    { "value": "gpt-5-mini" },
                    { "id": "gpt-4.1" }
                  ]
                }
              ]
            }
            """;
        using var doc = JsonDocument.Parse(json);
        var models = CopilotAcpClient.ParseNewSessionModels(doc.RootElement);
        Assert.Equal(["gpt-4o", "claude-sonnet-4.5", "gpt-4.1", "gpt-5-mini"], models);
    }

    [Fact]
    public void GetDefaultCopilotModels_ReturnsAutoModelWithStandardEffort()
    {
        var provider = new ProviderConfig { Id = "github-models", Name = "GitHub Copilot (PAT)", Kind = ProviderKind.GitHubModels };
        var models = CopilotAcpClient.GetDefaultCopilotModels(provider);
        var auto = Assert.Single(models);
        Assert.Equal(CopilotAcpClient.AutoModelId, auto.Id);
        Assert.Equal(CopilotAcpClient.AutoModelDisplayName, auto.DisplayName);
        Assert.Equal([ThinkingEffort.Standard], auto.SupportedEfforts);
    }

    [Theory]
    [InlineData(null, ThinkingEffort.Standard)]
    [InlineData("", ThinkingEffort.High)]
    [InlineData("auto", ThinkingEffort.High)]
    [InlineData("Auto", ThinkingEffort.Standard)]
    public void BuildServerArguments_OmitsModelAndEffort_ForAutoMode(string? model, ThinkingEffort effort)
    {
        var args = CopilotAcpClient.BuildServerArguments(model, effort);
        Assert.Equal(["--acp", "--stdio"], args);
        Assert.DoesNotContain("--model", args);
        Assert.DoesNotContain(args, a => a.StartsWith("--effort=", StringComparison.Ordinal));
    }

    [Fact]
    public void WorkspaceStore_AutoRecoversAndMigratesGitHubCopilotModelsToAuto()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_ghrecover_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new KryonDesk.Core.Storage.WorkspaceStore(
                new KryonDesk.Core.Storage.PortablePaths(temp),
                new KryonDesk.Core.Security.SecretRedactor());

            var initial = new List<ProviderConfig>
            {
                new() { Id = "github-models", Name = "GitHub Models (PAT)", Kind = ProviderKind.GitHubModels, Enabled = true, CachedModels = [] }
            };
            store.SaveProviders(initial);

            var reloaded = store.LoadProviders();
            var gh = reloaded.Single(p => p.Kind == ProviderKind.GitHubModels);
            Assert.Equal(CopilotAcpClient.AutoModelId, gh.DefaultModel);
            Assert.Contains(gh.CachedModels, m => m.Id == CopilotAcpClient.AutoModelId);

            // Simulasikan data/providers.json lama yang hanya berisi model hardcoded tanpa "auto"
            gh.DefaultModel = "gpt-4.1";
            gh.CachedModels =
            [
                new ModelDescriptor { Id = "gpt-4.1", DisplayName = "GPT-4.1", ProviderId = gh.Id, ProviderName = gh.Name, ProviderKind = gh.Kind }
            ];
            store.SaveProviders([gh]);

            var migrated = store.LoadProviders().Single(p => p.Kind == ProviderKind.GitHubModels);
            Assert.Equal("GitHub Copilot", migrated.Name);
            Assert.Equal(CopilotAcpClient.AutoModelId, migrated.DefaultModel);
            var auto = Assert.Single(migrated.CachedModels);
            Assert.Equal(CopilotAcpClient.AutoModelId, auto.Id);
            Assert.Equal("Auto", auto.DisplayName);

            // Simulasikan data/providers.json dengan nama lama "GitHub Copilot (PAT)" dan DisplayName panjang
            migrated.Name = "GitHub Copilot (PAT)";
            auto.DisplayName = "Auto (GitHub Copilot CLI)";
            store.SaveProviders([migrated]);

            var normalized = store.LoadProviders().Single(p => p.Kind == ProviderKind.GitHubModels);
            Assert.Equal("GitHub Copilot", normalized.Name);
            Assert.Equal("Auto", normalized.CachedModels.Single().DisplayName);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void WorkspaceStore_PersistsPinnedFlag_AndPreservesTimestampWhenUnchanged()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_pin_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new KryonDesk.Core.Storage.WorkspaceStore(
                new KryonDesk.Core.Storage.PortablePaths(temp),
                new KryonDesk.Core.Security.SecretRedactor());

            var proj = new ProjectItem { Name = "PinnedProj", LocalPath = temp, IsPinned = true };
            store.SaveProjects([proj]);
            var loadedProj = Assert.Single(store.LoadProjects());
            Assert.True(loadedProj.IsPinned);

            var originalTime = new DateTimeOffset(2026, 1, 10, 8, 30, 0, TimeSpan.Zero);
            var conv = new ConversationRecord { Title = "Standalone", IsPinned = false, UpdatedAt = originalTime };
            store.SaveConversation(conv, touchTimestamp: false);

            conv.IsPinned = true;
            store.SaveConversation(conv, touchTimestamp: false);

            var loadedConv = Assert.Single(store.LoadConversations());
            Assert.True(loadedConv.IsPinned);
            Assert.Equal(originalTime, loadedConv.UpdatedAt);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, 500, 600, true, false, false)]     // Konten pendek (1 balasan), tidak scrollable -> sembunyikan keduanya
    [InlineData(100, 1500, 600, false, false, false)]  // Scrollable tapi tidak sedang di-scroll/hover -> sembunyikan keduanya
    [InlineData(0, 1500, 600, true, false, true)]      // Scrollable & di paling atas saat scroll -> hanya Scroll Down
    [InlineData(300, 1500, 600, true, true, true)]     // Scrollable & di tengah saat scroll -> keduanya tampil
    [InlineData(900, 1500, 600, true, true, false)]    // Scrollable & di paling bawah saat scroll -> hanya Scroll Up
    public void ChatScrollVisibilityHelper_ComputesExpectedVisibility(
        double offsetY,
        double extentHeight,
        double viewportHeight,
        bool isActive,
        bool expectedUp,
        bool expectedDown)
    {
        var (showUp, showDown) = KryonDesk.Core.Agent.ChatScrollVisibilityHelper.Compute(
            offsetY, extentHeight, viewportHeight, isActive);
        Assert.Equal(expectedUp, showUp);
        Assert.Equal(expectedDown, showDown);
    }

    [Fact]
    public void WorkspaceMode_DefaultsToAgent_AndRoundTripsChatOnly()
    {
        var settings = new AppSettings();
        Assert.Equal(WorkspaceMode.Agent, settings.DefaultWorkspaceMode);

        var temp = Path.Combine(Path.GetTempPath(), "kryon_wsmode_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var rec = new ConversationRecord { WorkspaceMode = WorkspaceMode.ChatOnly };
            KryonDesk.Core.Storage.JsonFileStore.SaveAtomic(temp, rec);
            var loaded = KryonDesk.Core.Storage.JsonFileStore.LoadOrDefault(temp, () => new ConversationRecord());
            Assert.Equal(WorkspaceMode.ChatOnly, loaded.WorkspaceMode);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
