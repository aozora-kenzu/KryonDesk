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
    public void MarkdownParser_HidesHtmlCommentsOutsideCodeBlocks_AndPreservesInsideCode()
    {
        const string md = """
            ## Tujuan Proyek

            <!-- Jelaskan tujuan utama proyek ini. -->

            <!--
            Komentar multi-baris
            yang harus disembunyikan
            -->

            - Bahasa: <!-- JavaScript / TypeScript --> C#
            - Gunakan inline code `<!-- tetap tampil -->` di sini.

            ```markdown
            <!-- Komentar di dalam code block wajib tetap tampil -->
            ```
            """;

        var blocks = MarkdownParser.ParseBlocks(md);
        Assert.Equal(3, blocks.Count);
        Assert.Equal(MdBlockKind.Heading, blocks[0].Kind);
        Assert.Equal(MdBlockKind.BulletList, blocks[1].Kind);
        Assert.Equal(MdBlockKind.CodeBlock, blocks[2].Kind);

        Assert.DoesNotContain("Jelaskan tujuan utama", blocks[1].Items[0]);
        Assert.DoesNotContain("<!--", blocks[1].Items[0]);
        Assert.Contains("Bahasa:", blocks[1].Items[0]);
        Assert.Contains("C#", blocks[1].Items[0]);

        Assert.Contains("<!-- tetap tampil -->", blocks[1].Items[1]);
        Assert.Contains("<!-- Komentar di dalam code block wajib tetap tampil -->", blocks[2].Text);
    }

    [Fact]
    public void MarkdownParser_HandlesNestedInlinesGlobAndStrikethrough()
    {
        var nestedBoldCode = MarkdownParser.ParseInlines("**`MainWindow.axaml`** and **Fix `App.cs`:**");
        Assert.Contains(nestedBoldCode, i => i.IsCode && i.IsBold && i.Text == "MainWindow.axaml");
        Assert.Contains(nestedBoldCode, i => i.IsCode && i.IsBold && i.Text == "App.cs");
        Assert.DoesNotContain(nestedBoldCode, i => i.Text.Contains("**", StringComparison.Ordinal));

        var boldItalicStrike = MarkdownParser.ParseInlines("**bold *italic*** and ~~removed~~");
        Assert.Contains(boldItalicStrike, i => i.IsBold && i.IsItalic && i.Text == "italic");
        Assert.Contains(boldItalicStrike, i => i.IsStrikethrough && i.Text == "removed");

        var glob = MarkdownParser.ParseInlines("Match *.cs and *.axaml");
        Assert.DoesNotContain(glob, i => i.IsItalic);
        Assert.Contains(glob, i => i.Text.Contains("*.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void MarkdownParser_HandlesTablesWithPipesInCodeAndBrAndNoBlankLine()
    {
        const string md = """
            Summary right before table:
            | Col A | Col B |
            | --- | --- |
            | `a | b` | Line1<br>Line2 |
            """;

        var blocks = MarkdownParser.ParseBlocks(md);
        Assert.Equal(2, blocks.Count);
        Assert.Equal(MdBlockKind.Paragraph, blocks[0].Kind);
        Assert.Equal(MdBlockKind.Table, blocks[1].Kind);
        Assert.Equal(2, blocks[1].TableRows.Count);
        Assert.Equal(2, blocks[1].TableRows[1].Count);
        Assert.Contains(blocks[1].TableCellInlines[1][0], i => i.IsCode && i.Text == "a | b");
        Assert.Contains(blocks[1].TableCellInlines[1][1], i => i.Kind == MdInlineKind.LineBreak);
    }

    [Fact]
    public void MarkdownParser_HandlesNestedListsOrderedNumbersTaskListsAndNestedFences()
    {
        const string md = """
            1. First step

               ```cs
               var x = 1;
               ```

            2. Second step
               - [x] Done item
               - [ ] Pending item

            ````markdown
            Example:
            ```csharp
            Console.WriteLine("nested");
            ```
            ````

            ~~~json
            {"ok":true}
            ~~~
            """;

        var blocks = MarkdownParser.ParseBlocks(md);
        var ordered = Assert.Single(blocks, b => b.Kind == MdBlockKind.OrderedList);
        Assert.Equal(2, ordered.ListItems.Count);
        Assert.Equal("1.", ordered.ListItems[0].Marker);
        Assert.Equal("2.", ordered.ListItems[1].Marker);
        Assert.Contains(ordered.ListItems[0].Children, c => c.Kind == MdBlockKind.CodeBlock && c.Language == "cs");

        var subList = Assert.Single(ordered.ListItems[1].Children, c => c.Kind == MdBlockKind.BulletList);
        Assert.True(subList.ListItems[0].IsTaskChecked);
        Assert.False(subList.ListItems[1].IsTaskChecked);

        var codeBlocks = blocks.Where(b => b.Kind == MdBlockKind.CodeBlock).ToList();
        Assert.Equal(2, codeBlocks.Count);
        Assert.Equal("markdown", codeBlocks[0].Language);
        Assert.Contains("```csharp", codeBlocks[0].Text);
        Assert.Equal("json", codeBlocks[1].Language);
    }

    [Fact]
    public void MarkdownParser_PreservesSingleNewlineAsLineBreak()
    {
        var inlines = MarkdownParser.ParseInlines("**File:** A\n**Status:** OK");
        Assert.Contains(inlines, i => i.Kind == MdInlineKind.LineBreak);
    }

    [Fact]
    public void MarkdownParser_ParsesClickableWebLinksAndValidatesSafeExternalSchemes()
    {
        var httpsPrefix = Uri.UriSchemeHttps + "://";
        var httpPrefix = Uri.UriSchemeHttp + "://";
        var host = string.Join('.', "example", "test");

        var consoleUrl = $"{httpsPrefix}{host}/console";
        var namedInlines = MarkdownParser.ParseInlines($"Buka [Cloud Console]({consoleUrl}).");
        var namedLink = Assert.Single(namedInlines, i => i.IsLink);
        Assert.Equal("Cloud Console", namedLink.Text);
        Assert.Equal(consoleUrl, namedLink.Target);

        var bareUrl = $"{httpsPrefix}{host}/apis/library/mail?project=123456";
        var bareInlines = MarkdownParser.ParseInlines($"Aktifkan API di: {bareUrl}");
        var bareLink = Assert.Single(bareInlines, i => i.IsLink);
        Assert.Equal(bareUrl, bareLink.Target);

        // Link web berlabel nama file (mis. README.md) harus tetap menjadi Link web, bukan FileRef lokal
        var readmeUrl = $"{httpsPrefix}{host}/repo/blob/main/README.md";
        var docLinkInlines = MarkdownParser.ParseInlines($"Lihat [README.md]({readmeUrl})");
        var docLink = Assert.Single(docLinkInlines, i => i.IsLink);
        Assert.False(docLink.IsFileRef);
        Assert.Equal(readmeUrl, docLink.Target);

        // Validasi skema aman
        Assert.True(MarkdownParser.TryNormalizeExternalUrl(bareUrl, out var httpsUri));
        Assert.Equal("https", httpsUri!.Scheme);
        Assert.True(MarkdownParser.TryNormalizeExternalUrl($"{httpPrefix}localhost:8080/test", out var httpUri));
        Assert.Equal("http", httpUri!.Scheme);
        Assert.True(MarkdownParser.TryNormalizeExternalUrl($"www.{host}/docs", out var wwwUri));
        Assert.Equal($"{httpsPrefix}www.{host}/docs", wwwUri!.AbsoluteUri);
        Assert.True(MarkdownParser.TryNormalizeExternalUrl($"mailto:test@{host}", out _));

        Assert.False(MarkdownParser.TryNormalizeExternalUrl("file:///C:/Windows/System32/calc.exe", out _));
        Assert.False(MarkdownParser.TryNormalizeExternalUrl("javascript:alert(1)", out _));
        Assert.False(MarkdownParser.TryNormalizeExternalUrl("cmd.exe", out _));
        Assert.False(MarkdownParser.TryNormalizeExternalUrl($"{httpsPrefix}{host}/\r\nbad", out _));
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
