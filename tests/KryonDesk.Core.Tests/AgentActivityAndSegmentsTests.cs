using KryonDesk.Core.Agent;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class AgentActivityAndSegmentsTests
{
    [Theory]
    [InlineData(AgentStepKind.Read, "Read src/Foo.cs", "Viewing src/Foo.cs")]
    [InlineData(AgentStepKind.Search, "Finding files matching **/*.cs", "Finding files matching **/*.cs")]
    [InlineData(AgentStepKind.Search, "Search TODO", "Searching TODO")]
    [InlineData(AgentStepKind.Edit, "Edit MainWindow.axaml", "Editing MainWindow.axaml")]
    [InlineData(AgentStepKind.Edit, "Write Program.cs", "Editing Program.cs")]
    [InlineData(AgentStepKind.Search, "List src/", "Finding src/")]
    [InlineData(AgentStepKind.Command, "Run dotnet test", "Running dotnet test")]
    [InlineData(AgentStepKind.Git, "git status --short", "Checking git status --short")]
    public void FormatLiveAction_ProducesAntigravityStyleGerundLabels(AgentStepKind kind, string summary, string expected)
    {
        var step = new AgentStepItem { Kind = kind, Summary = summary };
        Assert.Equal(expected, AgentActivityFormatter.FormatLiveAction(step, hasReasoning: false));
    }

    [Fact]
    public void FormatLiveAction_HandlesNullAndLongSummaries()
    {
        Assert.Equal("Thinking...", AgentActivityFormatter.FormatLiveAction(null, hasReasoning: true));
        Assert.Equal("Working...", AgentActivityFormatter.FormatLiveAction(null, hasReasoning: false));

        var longStep = new AgentStepItem
        {
            Kind = AgentStepKind.Search,
            Summary = "Finding files matching a very long pattern across the entire repository structure right now"
        };
        var formatted = AgentActivityFormatter.FormatLiveAction(longStep, hasReasoning: false);
        Assert.True(formatted.Length <= 68);
        Assert.EndsWith("...", formatted);
    }

    [Fact]
    public void WorkspaceStore_RoundTripsAssistantSegments_AndRenamePreservesTimestamp()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_segments_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new WorkspaceStore(new PortablePaths(temp), new SecretRedactor());
            var originalTime = new DateTimeOffset(2026, 2, 14, 12, 0, 0, TimeSpan.Zero);

            var conv = new ConversationRecord
            {
                Title = "Initial Title",
                UpdatedAt = originalTime,
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "assistant",
                        Content = "Intro text\n\nFinal summary",
                        Segments =
                        [
                            new AssistantSegment { Kind = AssistantSegmentKind.Text, Text = "Intro text" },
                            new AssistantSegment
                            {
                                Kind = AssistantSegmentKind.Activity,
                                Reasoning = "Checking files",
                                DurationSeconds = 4.2,
                                Steps =
                                [
                                    new AgentStepItem { Kind = AgentStepKind.Search, Summary = "Finding files matching **/*.cs" }
                                ]
                            },
                            new AssistantSegment { Kind = AssistantSegmentKind.Text, Text = "Final summary" }
                        ]
                    }
                ]
            };

            store.SaveConversation(conv, touchTimestamp: false);

            // Simulasikan rename tanpa mengubah timestamp
            conv.Title = "Renamed Chat";
            store.SaveConversation(conv, touchTimestamp: false);

            var loaded = Assert.Single(store.LoadConversations());
            Assert.Equal("Renamed Chat", loaded.Title);
            Assert.Equal(originalTime, loaded.UpdatedAt);

            var msg = Assert.Single(loaded.Messages);
            Assert.Equal(3, msg.Segments.Count);
            Assert.Equal(AssistantSegmentKind.Text, msg.Segments[0].Kind);
            Assert.Equal(AssistantSegmentKind.Activity, msg.Segments[1].Kind);
            Assert.Equal(4.2, msg.Segments[1].DurationSeconds);
            Assert.Single(msg.Segments[1].Steps);
            Assert.Equal(AssistantSegmentKind.Text, msg.Segments[2].Kind);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void FormatToolDetails_TurnsRawJsonIntoReadableFieldsAndRange()
    {
        const string inputJson = """{"path":"C:\\EnvStackUI\\www\\apps_build\\MeNote\\frontend\\src\\App.tsx","view_range":[920,990]}""";
        var (details, range) = AgentActivityFormatter.FormatToolDetails(inputJson, null, AgentStepKind.Read);

        Assert.Equal("L920-990", range);
        Assert.Contains("File    : MeNote/frontend/src/App.tsx", details);
        Assert.Contains("Lines   : 920 - 990", details);
        Assert.DoesNotContain("{", details);
        Assert.DoesNotContain("\\\\", details);
    }

    [Fact]
    public void FormatToolDetails_HandlesFullFileSearchAndMergedOutput()
    {
        const string fullRangeJson = """{"path":"C:\\EnvStackUI\\www\\apps_build\\MeNote\\internal\\store\\versions.go","view_range":[1,-1]}""";
        var (fullDetails, fullRange) = AgentActivityFormatter.FormatToolDetails(fullRangeJson, null, AgentStepKind.Read);
        Assert.Equal("Full file", fullRange);
        Assert.Contains("Lines   : Full file", fullDetails);

        const string searchJson = """{"pattern":"**/*.axaml","paths":"C:\\EnvStackUI\\www\\apps_build\\WideGit"}""";
        var (searchDetails, _) = AgentActivityFormatter.FormatToolDetails(searchJson, "MainWindow.axaml\nChatView.axaml", AgentStepKind.Search);
        Assert.Contains("Search  : **/*.axaml", searchDetails);
        Assert.Contains("File    : EnvStackUI/www/apps_build/WideGit", searchDetails);
        Assert.Contains("Output:", searchDetails);
        Assert.Contains("MainWindow.axaml", searchDetails);
    }

    [Fact]
    public void CleanStepSummary_ShortensNoisyTruncatedPaths()
    {
        Assert.Equal(
            "Viewing App.tsx",
            AgentActivityFormatter.CleanStepSummary(@"Viewing ...ckUI\www\apps_build\MeNote\frontend\src\App.tsx", AgentStepKind.Read));
    }

    [Fact]
    public void CleanStepSummary_And_FormatLiveAction_HandleAcpFullPathsAndNeverProduceEllipsis()
    {
        const string agyReadTitle = "Read File /C:/EnvStackUI/www/apps_build/AgyDesk/src/AgyDesk.Core/Agy/AgyAcpClient.cs";
        const string agyLongViewTitle = "Read File /C:/EnvStackUI/www/apps_build/AgyDesk/src/AgyDesk.App/Views/MainWindow.axaml";

        Assert.Equal(
            "Analyzed AgyAcpClient.cs",
            AgentActivityFormatter.CleanStepSummary(agyReadTitle, AgentStepKind.Read));
        Assert.Equal(
            "Analyzed MainWindow.axaml",
            AgentActivityFormatter.CleanStepSummary(agyLongViewTitle, AgentStepKind.Read));
        Assert.Equal(
            "Updated task steps",
            AgentActivityFormatter.CleanStepSummary("Run update_steps", AgentStepKind.Command));
        Assert.Equal(
            "C:/EnvStackUI/www/apps_build/AgyDesk/src/AgyDesk.App/Views/MainWindow.axaml",
            AgentActivityFormatter.ExtractPathFromTitle(agyLongViewTitle));

        var liveStep = new AgentStepItem
        {
            Kind = AgentStepKind.Read,
            Summary = agyLongViewTitle,
            TargetPath = "/C:/EnvStackUI/www/apps_build/AgyDesk/src/AgyDesk.App/Views/MainWindow.axaml"
        };
        Assert.Equal("Viewing MainWindow.axaml", AgentActivityFormatter.FormatLiveAction(liveStep, hasReasoning: false));

        // Pastikan token terpotong "..." tidak pernah dianggap nama file valid
        Assert.Equal(string.Empty, AgentActivityFormatter.ExtractSafeFileName("..."));
        Assert.Equal(string.Empty, AgentActivityFormatter.ExtractSafeFileName("AgyAc..."));
    }

    [Fact]
    public void ParseToolCallLocation_ExtractsNormalizedWindowsPathAndLine()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {
              "update": {
                "sessionUpdate": "tool_call",
                "toolCallId": "tc-loc",
                "title": "Read File /C:/EnvStackUI/www/apps_build/KryonDesk/src/KryonDesk.App/Views/ChatView.axaml",
                "kind": "read",
                "status": "in_progress",
                "locations": [
                  { "path": "/C:/EnvStackUI/www/apps_build/KryonDesk/src/KryonDesk.App/Views/ChatView.axaml", "line": 42 }
                ]
              }
            }
            """);

        var (locPath, locLine) = KryonDesk.Core.Copilot.CopilotAcpClient.ParseToolCallLocation(doc.RootElement);
        Assert.Equal("C:/EnvStackUI/www/apps_build/KryonDesk/src/KryonDesk.App/Views/ChatView.axaml", locPath);
        Assert.Equal(42, locLine);
    }

    [Fact]
    public void ParseSessionUpdate_ExtractsBothRawInputAndToolOutput()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {
              "update": {
                "sessionUpdate": "tool_call_update",
                "toolCallId": "tc9",
                "title": "Viewing app.go",
                "kind": "read",
                "status": "completed",
                "rawInput": {"path": "C:\\repo\\app.go", "view_range": [1, 20]},
                "rawOutput": "package main\nfunc main() {}"
              }
            }
            """);

        var parsed = KryonDesk.Core.Copilot.CopilotAcpClient.ParseSessionUpdate(doc.RootElement);
        Assert.Equal("tool", parsed.Kind);
        Assert.Equal("tc9", parsed.ToolId);
        Assert.Contains("app.go", parsed.ToolDetails);
        Assert.Contains("package main", parsed.ToolOutput);
    }

    [Theory]
    [InlineData("execute", "git --no-pager diff --stat; Write-Output '— ChatView changes —'; git diff", AgentStepKind.Git, "Checked git diff", "Checking git diff")]
    [InlineData("execute", "git status --short; Write-Output '— WorkspaceLayoutClamper —'; Get-Content foo.cs", AgentStepKind.Git, "Checked git status", "Checking git status")]
    [InlineData("execute", "$p='src\\KryonDesk.App\\Views\\ChatView.axaml'; $i=0; Get-Content $p | ForEach-Object { $_ }", AgentStepKind.Command, "Read ChatView.axaml via PowerShell", "Viewing ChatView.axaml via PowerShell")]
    [InlineData("execute", "Write-Output '— turn nav bindings and handlers —'; Select-String -Path src\\ChatView.axaml -Pattern TurnNav", AgentStepKind.Command, "Searched text via PowerShell", "Searching text via PowerShell")]
    [InlineData("", "git --no-pager diff --numstat; Write-Output '— Navigator helper —'", AgentStepKind.Git, "Checked git diff", "Checking git diff")]
    [InlineData("edit", "Edit MainWindow.axaml", AgentStepKind.Edit, "Edited MainWindow.axaml", "Editing MainWindow.axaml")]
    public void ClassifyAcpToolKind_And_Summarize_DoNotMisclassifyPowerShellWriteOutputAsEdit(
        string kind,
        string title,
        AgentStepKind expectedKind,
        string expectedSummary,
        string expectedLiveAction)
    {
        var classified = AgentActivityFormatter.ClassifyAcpToolKind(kind, title);
        Assert.Equal(expectedKind, classified);

        var summary = AgentActivityFormatter.CleanStepSummary(title, classified);
        Assert.Equal(expectedSummary, summary);

        var live = AgentActivityFormatter.FormatLiveAction(
            new AgentStepItem { Kind = classified, Summary = summary },
            hasReasoning: false);
        Assert.Equal(expectedLiveAction, live);
    }
}
