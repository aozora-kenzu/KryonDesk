using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class ExportAndBudgetAnalyticsTests
{
    private static ConversationRecord BuildSampleConversation()
    {
        var created = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        return new ConversationRecord
        {
            Id = "conv-1",
            ProjectId = "proj-alpha",
            Title = "Fix: Export / Analytics <Test>?",
            GitBranch = "main",
            ModelId = "gpt-5",
            CreatedAt = created,
            UpdatedAt = created.AddMinutes(15),
            Messages =
            [
                new ChatMessage
                {
                    Role = "user",
                    Content = "Please summarize **changes** and check [docs](https://example.com/docs) plus [bad](javascript:alert(1)).",
                    Timestamp = created,
                    Attachments =
                    [
                        new ContextAttachment { Kind = AttachmentKind.File, Label = "Program.cs", Path = "src/Program.cs" }
                    ]
                },
                new ChatMessage
                {
                    Role = "assistant",
                    ModelDisplay = "GPT-5",
                    ProviderName = "OpenAI",
                    Content = "# Summary\n\n<script>alert(1)</script>\n\n```csharp\nConsole.WriteLine(\"ok\");\n```\n\n- First item\n- Second `inline` item",
                    ReasoningContent = "Checked AST and formatting carefully.",
                    DurationSeconds = 2.5,
                    Timestamp = created.AddMinutes(1),
                    Usage = new TokenUsage
                    {
                        InputTokens = 1000,
                        OutputTokens = 500,
                        ReasoningTokens = 100,
                        EstimatedCostUsd = 0.1234
                    },
                    PlanSteps =
                    [
                        new PlanStepItem { Title = "Write export helper", Status = PlanStepStatus.Done },
                        new PlanStepItem { Title = "Run tests", Status = PlanStepStatus.Pending }
                    ],
                    Steps =
                    [
                        new AgentStepItem
                        {
                            Kind = AgentStepKind.Read,
                            Summary = "Read Program.cs",
                            Status = AgentStepStatus.Completed,
                            DurationMs = 42
                        }
                    ],
                    FileDiffs =
                    [
                        new FileDiffRecord
                        {
                            RelativePath = "src/Program.cs",
                            AddedLines = 12,
                            RemovedLines = 3
                        }
                    ]
                }
            ]
        };
    }

    [Fact]
    public void BuildSuggestedFileName_SanitizesInvalidCharactersAndAppendsDate()
    {
        var conv = BuildSampleConversation();
        var fileName = ConversationExportService.BuildSuggestedFileName(conv, ".HTML");

        Assert.EndsWith(".html", fileName);
        Assert.DoesNotContain(":", fileName);
        Assert.DoesNotContain("/", fileName);
        Assert.DoesNotContain("<", fileName);
        Assert.DoesNotContain(">", fileName);
        Assert.DoesNotContain("?", fileName);
        Assert.DoesNotContain(" ", fileName);
    }

    [Fact]
    public void ExportToMarkdown_IncludesMetadataReasoningPlanStepsAndDiffs()
    {
        var conv = BuildSampleConversation();
        var md = ConversationExportService.ExportToMarkdown(conv, "KryonDesk");

        Assert.Contains("# Fix: Export / Analytics <Test>?", md);
        Assert.Contains("**Project:** KryonDesk", md);
        Assert.Contains("**Branch:** `main`", md);
        Assert.Contains("Thought process", md);
        Assert.Contains("Checked AST and formatting carefully.", md);
        Assert.Contains("- [x] Write export helper", md);
        Assert.Contains("- [ ] Run tests", md);
        Assert.Contains("Activity (1 steps)", md);
        Assert.Contains("`src/Program.cs` (+12 / -3)", md);
    }

    [Fact]
    public void ExportToHtml_EscapesScriptsAndBlocksUnsafeSchemes()
    {
        var conv = BuildSampleConversation();
        var html = ConversationExportService.ExportToHtml(conv, "KryonDesk");

        Assert.StartsWith("<!DOCTYPE html>", html);
        Assert.Contains("background: #000000", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("href=\"https://example.com/docs\"", html);
        Assert.DoesNotContain("javascript:alert(1)", html);
        Assert.Contains("<h1>Summary</h1>", html);
        Assert.Contains("<div class=\"code-lang\">csharp</div>", html);
        Assert.Contains("<code>inline</code>", html);
    }

    [Fact]
    public void ComputeAnalytics_AggregatesProjectEntriesAndEvaluatesBudgetStates()
    {
        var now = new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
        var usage = new UsageSummary
        {
            ProjectEntries =
            [
                new ProjectUsageEntry
                {
                    ProjectId = "p1",
                    ProjectName = "Old Name",
                    MonthKey = "2026-12",
                    Requests = 5,
                    InputTokens = 10_000,
                    OutputTokens = 2_000,
                    EstimatedCostUsd = 8.5
                },
                new ProjectUsageEntry
                {
                    ProjectId = "p1",
                    ProjectName = "Old Name",
                    MonthKey = "2026-11",
                    Requests = 2,
                    InputTokens = 4_000,
                    OutputTokens = 1_000,
                    EstimatedCostUsd = 3.0
                },
                new ProjectUsageEntry
                {
                    ProjectId = "p2",
                    ProjectName = "Beta App",
                    MonthKey = "2026-12",
                    Requests = 1,
                    InputTokens = 2_000,
                    OutputTokens = 500,
                    EstimatedCostUsd = 0.5
                }
            ]
        };

        var projects = new[] { new ProjectItem { Id = "p1", Name = "KryonDesk" } };

        var disabled = ByokBudgetAnalyticsHelper.ComputeAnalytics(usage, [], projects, [], 0, 80, now);
        Assert.Equal(ByokBudgetStatus.Disabled, disabled.Budget.Status);
        Assert.Equal(2, disabled.Projects.Count);
        Assert.Equal("KryonDesk", disabled.Projects[0].ProjectName);
        Assert.Equal(11.5, disabled.Projects[0].TotalCostUsd, 4);
        Assert.Equal(8.5, disabled.Projects[0].CurrentMonthCostUsd, 4);

        var normal = ByokBudgetAnalyticsHelper.ComputeAnalytics(usage, [], projects, [], 20.0, 80, now);
        Assert.Equal(ByokBudgetStatus.Normal, normal.Budget.Status);
        Assert.Equal(9.0, normal.Budget.CurrentMonthCostUsd, 4);

        var warning = ByokBudgetAnalyticsHelper.ComputeAnalytics(usage, [], projects, [], 10.0, 80, now);
        Assert.Equal(ByokBudgetStatus.Warning, warning.Budget.Status);

        var exceeded = ByokBudgetAnalyticsHelper.ComputeAnalytics(usage, [], projects, [], 8.0, 80, now);
        Assert.Equal(ByokBudgetStatus.Exceeded, exceeded.Budget.Status);
    }

    [Fact]
    public void ComputeAnalytics_BackfillsFromByokConversationsAndSkipsAccountProviders()
    {
        var now = new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
        var providers = new[]
        {
            new ProviderConfig { Id = "openai-1", Name = "OpenAI", Kind = ProviderKind.OpenAI },
            new ProviderConfig { Id = "agy-1", Name = "Antigravity CLI", Kind = ProviderKind.AntigravityCli }
        };
        var conversations = new[]
        {
            new ConversationRecord
            {
                Id = "c1",
                ProjectId = "p1",
                ProviderId = "openai-1",
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "assistant",
                        Timestamp = now,
                        Usage = new TokenUsage { InputTokens = 1000, OutputTokens = 500, EstimatedCostUsd = 1.25 }
                    }
                ]
            },
            new ConversationRecord
            {
                Id = "c2",
                ProjectId = "p2",
                ProviderId = "agy-1",
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "assistant",
                        Timestamp = now,
                        Usage = new TokenUsage { InputTokens = 5000, OutputTokens = 2000, EstimatedCostUsd = 9.99 }
                    }
                ]
            }
        };

        var snap = ByokBudgetAnalyticsHelper.ComputeAnalytics(
            new UsageSummary(),
            conversations,
            [new ProjectItem { Id = "p1", Name = "Main" }],
            providers,
            10.0,
            80,
            now);

        var single = Assert.Single(snap.Projects);
        Assert.Equal("Main", single.ProjectName);
        Assert.Equal(1.25, single.CurrentMonthCostUsd, 4);
    }

    [Fact]
    public void ProviderRouter_RecordUsage_UpdatesEntriesAndProjectEntriesForByokOnly()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"kryon-test-{Guid.NewGuid():N}");
        try
        {
            var paths = new PortablePaths(tempRoot);
            var redactor = new SecretRedactor();
            var store = new WorkspaceStore(paths, redactor);
            var log = new AppLogService(paths, redactor);
            using var http = new HttpClient();
            var router = new ProviderRouter(http, store, log);

            var byokProvider = new ProviderConfig { Id = "p-byok", Name = "OpenAI", Kind = ProviderKind.OpenAI };
            var model = new ModelDescriptor { Id = "gpt-5", InputPricePerMillion = 10.0, OutputPricePerMillion = 20.0 };
            var usage = new TokenUsage { InputTokens = 1_000, OutputTokens = 500 };

            router.RecordUsage(byokProvider, model, "gpt-5", usage, "proj-x", "Project X");

            var agyProvider = new ProviderConfig { Id = "p-agy", Name = "Antigravity CLI", Kind = ProviderKind.AntigravityCli };
            router.RecordUsage(agyProvider, null, "gemini", new TokenUsage { InputTokens = 5_000 }, "proj-x", "Project X");

            var saved = store.LoadUsage();
            var modelEntry = Assert.Single(saved.Entries);
            Assert.Equal("p-byok", modelEntry.ProviderId);

            var projEntry = Assert.Single(saved.ProjectEntries);
            Assert.Equal("proj-x", projEntry.ProjectId);
            Assert.Equal("Project X", projEntry.ProjectName);
            Assert.Equal(1_500, projEntry.TotalTokens);
            Assert.Equal(0.02, projEntry.EstimatedCostUsd, 5);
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
