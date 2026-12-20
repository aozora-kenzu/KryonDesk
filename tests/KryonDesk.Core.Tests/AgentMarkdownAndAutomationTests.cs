using KryonDesk.Core.Agent;
using KryonDesk.Core.Automations;
using KryonDesk.Core.Git;
using KryonDesk.Core.Markdown;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class AgentMarkdownAndAutomationTests
{
    [Fact]
    public void UnifiedDiffBuilder_CountsAddedAndRemovedLines()
    {
        var diff = UnifiedDiffBuilder.Build(
            "src/Test.cs",
            "C:\\repo\\src\\Test.cs",
            "line1\nline2\nline3",
            "line1\nline2-updated\nline3\nline4");

        Assert.Equal(2, diff.AddedLines);
        Assert.Equal(1, diff.RemovedLines);
        Assert.Contains("@@", diff.UnifiedDiff);
        Assert.Contains("-line2", diff.UnifiedDiff);
        Assert.Contains("+line2-updated", diff.UnifiedDiff);
        Assert.Contains("+line4", diff.UnifiedDiff);
    }

    [Theory]
    [InlineData("read_file", null, ToolRiskLevel.ReadOnly)]
    [InlineData("edit_file", null, ToolRiskLevel.FileWrite)]
    [InlineData("run_command", "{\"command\":\"dotnet test\"}", ToolRiskLevel.ShellSafe)]
    [InlineData("run_command", "{\"command\":\"rm -rf /\"}", ToolRiskLevel.ShellSensitive)]
    [InlineData("run_command", "{\"command\":\"git push --force origin main\"}", ToolRiskLevel.ShellSensitive)]
    public void PermissionPolicy_ClassifiesToolsAndCommands(string tool, string? cmd, ToolRiskLevel expected)
    {
        Assert.Equal(expected, PermissionPolicy.Classify(tool, cmd));
    }

    [Theory]
    [InlineData(PermissionMode.Turbo, ToolRiskLevel.ShellSensitive, false)]
    [InlineData(PermissionMode.Auto, ToolRiskLevel.FileWrite, false)]
    [InlineData(PermissionMode.Auto, ToolRiskLevel.ShellSensitive, true)]
    [InlineData(PermissionMode.RequestReview, ToolRiskLevel.ReadOnly, false)]
    [InlineData(PermissionMode.RequestReview, ToolRiskLevel.FileWrite, true)]
    public void PermissionPolicy_EvaluatesApprovalCorrectly(PermissionMode mode, ToolRiskLevel risk, bool expected)
    {
        Assert.Equal(expected, PermissionPolicy.RequiresApproval(mode, risk));
    }

    [Fact]
    public async Task WorkspaceTools_ReadWriteEditSearchList_WorkInTempDir()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_tools_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var tools = new WorkspaceTools(new SecretRedactor());

            var writeRes = await tools.ExecuteAsync(
                "write_file",
                """{"path":"hello.cs","content":"class Hello {}\n// line2"}""",
                temp, HostMode.Local, null, CancellationToken.None);
            Assert.False(writeRes.IsError);
            Assert.NotNull(writeRes.Diff);
            Assert.True(writeRes.Diff!.IsNewFile);

            var readRes = await tools.ExecuteAsync(
                "read_file",
                """{"path":"hello.cs","start_line":1,"end_line":2}""",
                temp, HostMode.Local, null, CancellationToken.None);
            Assert.False(readRes.IsError);
            Assert.Contains("class Hello", readRes.Output);

            var editRes = await tools.ExecuteAsync(
                "edit_file",
                """{"path":"hello.cs","target":"line2","replacement":"updated"}""",
                temp, HostMode.Local, null, CancellationToken.None);
            Assert.False(editRes.IsError);
            Assert.NotNull(editRes.Diff);
            Assert.Equal(1, editRes.Diff!.AddedLines);
            Assert.Equal(1, editRes.Diff.RemovedLines);

            var searchRes = await tools.ExecuteAsync(
                "search_files",
                """{"query":"updated"}""",
                temp, HostMode.Local, null, CancellationToken.None);
            Assert.False(searchRes.IsError);
            Assert.Contains("hello.cs:2", searchRes.Output);

            var listRes = await tools.ExecuteAsync(
                "list_directory",
                """{}""",
                temp, HostMode.Local, null, CancellationToken.None);
            Assert.False(listRes.IsError);
            Assert.Contains("hello.cs", listRes.Output);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void MarkdownParser_ParsesHeadingCodeBlockListTableAndInlines()
    {
        const string md = """
            # Title

            Use `code` and **bold** with [App.cs](file:///src/App.cs).

            ```csharp
            Console.WriteLine("hi");
            ```

            - item 1
            - item 2

            | A | B |
            | --- | --- |
            | 1 | 2 |
            """;

        var blocks = MarkdownParser.ParseBlocks(md);
        Assert.Contains(blocks, b => b.Kind == MdBlockKind.Heading && b.Level == 1);
        Assert.Contains(blocks, b => b.Kind == MdBlockKind.CodeBlock && b.Language == "csharp");
        Assert.Contains(blocks, b => b.Kind == MdBlockKind.BulletList && b.Items.Count == 2);
        Assert.Contains(blocks, b => b.Kind == MdBlockKind.Table && b.TableRows.Count == 2);

        var inlines = MarkdownParser.ParseInlines("Use `x` and **y** and [File.cs](file:///File.cs)");
        Assert.Contains(inlines, i => i.Kind == MdInlineKind.Code && i.Text == "x");
        Assert.Contains(inlines, i => i.Kind == MdInlineKind.Bold && i.Text == "y");
        Assert.Contains(inlines, i => i.Kind == MdInlineKind.FileRef && i.Text == "File.cs");
    }

    [Fact]
    public void AutomationScheduler_IsDue_EvaluatesEnabledAndInterval()
    {
        var now = DateTimeOffset.UtcNow;
        var task = new AutomationTask { Enabled = true, IntervalMinutes = 30, Prompt = "check" };
        Assert.True(AutomationSchedulerService.IsDue(task, now));

        task.LastRunAt = now.AddMinutes(-10);
        Assert.False(AutomationSchedulerService.IsDue(task, now));

        task.LastRunAt = now.AddMinutes(-31);
        Assert.True(AutomationSchedulerService.IsDue(task, now));

        task.Enabled = false;
        Assert.False(AutomationSchedulerService.IsDue(task, now));
    }

    [Fact]
    public void GitService_IsGitRepository_ReturnsFalseForPlainTempDir()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_nogit_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            Assert.False(GitService.IsGitRepository(temp));
            Directory.CreateDirectory(Path.Combine(temp, ".git"));
            Assert.True(GitService.IsGitRepository(temp));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }
}
