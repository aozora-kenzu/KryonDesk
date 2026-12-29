using KryonDesk.Core.Agent;
using KryonDesk.Core.Markdown;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class MarkdownFileLinksAndBadgesTests
{
    [Theory]
    [InlineData("AppLogService.cs", "C#")]
    [InlineData("src/KryonDesk.App/App.axaml", "<>")]
    [InlineData("app.manifest", "<>")]
    [InlineData("ci.yml", "Y")]
    [InlineData("release.yaml", "Y")]
    [InlineData("scripts/publish.ps1", ">_")]
    [InlineData("build.sh", ">_")]
    [InlineData("README.md", "M↓")]
    [InlineData("settings.json", "{}")]
    [InlineData("index.ts", "TS")]
    [InlineData("script.py", "PY")]
    [InlineData("Dockerfile", "⚙")]
    [InlineData("file:///c:/repo/AppLogService.cs#L10-L20", "C#")]
    [InlineData("unknown.bin", "◈")]
    public void FileTypeBadgeHelper_Resolve_ReturnsExpectedGlyph(string input, string expectedGlyph)
    {
        var badge = FileTypeBadgeHelper.Resolve(input);
        Assert.Equal(expectedGlyph, badge.Glyph);
        Assert.StartsWith("#", badge.ColorHex);
    }

    [Fact]
    public void MarkdownParser_TryParseLocalFileLink_ParsesPathsAndLineFragments()
    {
        Assert.True(MarkdownParser.TryParseLocalFileLink("file:///c:/EnvStackUI/app.manifest", out var p1));
        Assert.Equal(Path.GetFullPath(@"c:\EnvStackUI\app.manifest"), p1.LocalPath);
        Assert.Null(p1.StartLine);
        Assert.Null(p1.EndLine);

        Assert.True(MarkdownParser.TryParseLocalFileLink("file:///c:/EnvStackUI/AppLogService.cs#L10-L20", out var p2));
        Assert.Equal(Path.GetFullPath(@"c:\EnvStackUI\AppLogService.cs"), p2.LocalPath);
        Assert.Equal(10, p2.StartLine);
        Assert.Equal(20, p2.EndLine);

        Assert.True(MarkdownParser.TryParseLocalFileLink("file:///c:/EnvStackUI/my%20file.cs#L42", out var p3));
        Assert.Equal(Path.GetFullPath(@"c:\EnvStackUI\my file.cs"), p3.LocalPath);
        Assert.Equal(42, p3.StartLine);
        Assert.Null(p3.EndLine);

        // Fragment non-line tidak boleh menggagalkan link file valid
        Assert.True(MarkdownParser.TryParseLocalFileLink("file:///c:/EnvStackUI/README.md#overview", out var p4));
        Assert.Equal(Path.GetFullPath(@"c:\EnvStackUI\README.md"), p4.LocalPath);
        Assert.Null(p4.StartLine);
    }

    [Theory]
    [InlineData("http://example.com/a.cs")]
    [InlineData("https://example.com/a.cs")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file://evil-host/share/a.cs")]
    [InlineData("file:///c:/repo/bad\npath.cs")]
    [InlineData("")]
    public void MarkdownParser_TryParseLocalFileLink_RejectsUnsafeOrRemoteTargets(string rawTarget)
    {
        Assert.False(MarkdownParser.TryParseLocalFileLink(rawTarget, out _));
    }

    [Fact]
    public void MarkdownParser_ParseBlocks_HandlesAntigravityStyleNestedListWithFileLinksAndCodePills()
    {
        const string markdown = """
            3. **Batch 3 — Metadata & Logging (`BUG-R11`–`BUG-R15`)**
               - [app.manifest](file:///c:/EnvStackUI/app.manifest): diperbarui ke `version="2.1.0.0" name="KryonDesk"`.
               - [ci.yml](file:///c:/EnvStackUI/ci.yml) & [README.md](file:///c:/EnvStackUI/README.md): `FileShare.ReadWrite`.
            """;

        var blocks = MarkdownParser.ParseBlocks(markdown);
        var ordered = Assert.Single(blocks, b => b.Kind == MdBlockKind.OrderedList);
        var topItem = Assert.Single(ordered.ListItems);
        var nestedList = Assert.Single(topItem.Children, c => c.Kind == MdBlockKind.BulletList);
        Assert.Equal(2, nestedList.ListItems.Count);

        var firstInlines = nestedList.ListItems[0].Children[0].Inlines;
        var manifestRef = Assert.Single(firstInlines, i => i.IsFileRef && i.Text == "app.manifest");
        Assert.Equal("file:///c:/EnvStackUI/app.manifest", manifestRef.Target);
        Assert.Contains(firstInlines, i => i.IsCode && i.Text == "version=\"2.1.0.0\" name=\"KryonDesk\"");

        var secondInlines = nestedList.ListItems[1].Children[0].Inlines;
        Assert.Contains(secondInlines, i => i.IsFileRef && i.Text == "ci.yml");
        Assert.Contains(secondInlines, i => i.IsFileRef && i.Text == "README.md");
        Assert.Contains(secondInlines, i => i.IsCode && i.Text == "FileShare.ReadWrite");
    }

    [Fact]
    public void LocalFilePreviewHelper_FormatBreadcrumb_RelativeAndFallback()
    {
        var root = Path.Combine(Path.GetTempPath(), "KryonDeskRepo");
        var file = Path.Combine(root, "src", "KryonDesk.App", "Controls", "MarkdownView.cs");
        var relative = LocalFilePreviewHelper.FormatBreadcrumb(file, root);
        Assert.Equal("KryonDeskRepo › src › KryonDesk.App › Controls › MarkdownView.cs", relative);

        var outside = Path.Combine(Path.GetTempPath(), "a", "b", "c", "d", "file.txt");
        var fallback = LocalFilePreviewHelper.FormatBreadcrumb(outside, root);
        Assert.Equal("b › c › d › file.txt", fallback);
    }

    [Fact]
    public void LocalFilePreviewHelper_TryReadTextPreview_HandlesTextBinaryTruncatedAndMissing()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-preview-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            Assert.False(LocalFilePreviewHelper.TryReadTextPreview(Path.Combine(dir, "missing.cs"), out _, out var missingNote, out _));
            Assert.Contains("not found", missingNote, StringComparison.OrdinalIgnoreCase);

            var textFile = Path.Combine(dir, "sample.cs");
            File.WriteAllText(textFile, "line1\nline2\nline3");
            Assert.True(LocalFilePreviewHelper.TryReadTextPreview(textFile, out var text, out var textNote, out var isTextBin));
            Assert.False(isTextBin);
            Assert.Contains("line2", text);
            Assert.Contains("3 lines", textNote);

            var binFile = Path.Combine(dir, "blob.bin");
            File.WriteAllBytes(binFile, [0x4D, 0x5A, 0x00, 0x90, 0x00]);
            Assert.True(LocalFilePreviewHelper.TryReadTextPreview(binFile, out var binText, out var binNote, out var isBin));
            Assert.True(isBin);
            Assert.Equal(string.Empty, binText);
            Assert.Contains("Binary", binNote);

            var largeFile = Path.Combine(dir, "large.txt");
            File.WriteAllText(largeFile, new string('x', 4096));
            Assert.True(LocalFilePreviewHelper.TryReadTextPreview(largeFile, out var truncText, out var truncNote, out var isTruncBin, out var isTruncated, maxBytes: 1024));
            Assert.False(isTruncBin);
            Assert.True(isTruncated);
            Assert.Equal(1024, truncText.Length);
            Assert.Contains("truncated", truncNote, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void LocalFilePreviewHelper_TrySaveTextFile_PreservesEncodingBomAndLineEndings()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-save-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // Tolak file yang belum ada atau folder
            Assert.False(LocalFilePreviewHelper.TrySaveTextFile(Path.Combine(dir, "missing.txt"), "abc", out var missingNote));
            Assert.Contains("no longer exists", missingNote, StringComparison.OrdinalIgnoreCase);
            Assert.False(LocalFilePreviewHelper.TrySaveTextFile(dir, "abc", out var dirNote));
            Assert.Contains("directory", dirNote, StringComparison.OrdinalIgnoreCase);

            // UTF-8 tanpa BOM + CRLF tetap terjaga
            var utf8NoBom = Path.Combine(dir, "nobom.csproj");
            File.WriteAllBytes(utf8NoBom, System.Text.Encoding.UTF8.GetBytes("<Version>1.0.0</Version>\r\n<Name>Test</Name>\r\n"));
            Assert.True(LocalFilePreviewHelper.TrySaveTextFile(utf8NoBom, "<Version>1.0.1</Version>\r\n<Name>Test</Name>\r\n", out var saveNote));
            Assert.Contains("lines", saveNote, StringComparison.OrdinalIgnoreCase);
            var noBomBytes = File.ReadAllBytes(utf8NoBom);
            Assert.False(noBomBytes.Length >= 3 && noBomBytes[0] == 0xEF && noBomBytes[1] == 0xBB && noBomBytes[2] == 0xBF);
            Assert.Equal("<Version>1.0.1</Version>\r\n<Name>Test</Name>\r\n", System.Text.Encoding.UTF8.GetString(noBomBytes));

            // UTF-8 dengan BOM tetap terjaga
            var utf8Bom = Path.Combine(dir, "bom.txt");
            var bomPrefix = new byte[] { 0xEF, 0xBB, 0xBF };
            File.WriteAllBytes(utf8Bom, [.. bomPrefix, .. System.Text.Encoding.UTF8.GetBytes("old\nline")]);
            Assert.True(LocalFilePreviewHelper.TrySaveTextFile(utf8Bom, "new\nline", out _));
            var savedBomBytes = File.ReadAllBytes(utf8Bom);
            Assert.True(savedBomBytes.Length >= 3 && savedBomBytes[0] == 0xEF && savedBomBytes[1] == 0xBB && savedBomBytes[2] == 0xBF);
            Assert.Equal("new\nline", System.Text.Encoding.UTF8.GetString(savedBomBytes, 3, savedBomBytes.Length - 3));

            // Pastikan tidak ada file temp tertinggal
            Assert.Empty(Directory.GetFiles(dir, "*.kryontmp"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void LocalFilePreviewHelper_ImageHelpers_ValidateFormatAndSizeAndReadBytes()
    {
        Assert.True(LocalFilePreviewHelper.IsSupportedImageFile("hero.png"));
        Assert.True(LocalFilePreviewHelper.IsSupportedImageFile("photo.JPG"));
        Assert.True(LocalFilePreviewHelper.IsSupportedImageFile("icon.ico"));
        Assert.True(LocalFilePreviewHelper.IsSupportedImageFile("anim.webp"));
        Assert.False(LocalFilePreviewHelper.IsSupportedImageFile("app.exe"));
        Assert.False(LocalFilePreviewHelper.IsSupportedImageFile("notes.md"));
        Assert.False(LocalFilePreviewHelper.IsSupportedImageFile(""));

        var dir = Path.Combine(Path.GetTempPath(), $"kryon-img-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            Assert.False(LocalFilePreviewHelper.TryReadImageBytes(Path.Combine(dir, "missing.png"), out _, out _, out var missingNote));
            Assert.Contains("not found", missingNote, StringComparison.OrdinalIgnoreCase);

            var txtPath = Path.Combine(dir, "file.txt");
            File.WriteAllText(txtPath, "not image");
            Assert.False(LocalFilePreviewHelper.TryReadImageBytes(txtPath, out _, out _, out var unsupNote));
            Assert.Contains("Unsupported", unsupNote, StringComparison.OrdinalIgnoreCase);

            var jpgPath = Path.Combine(dir, "sample.jpg");
            byte[] payload = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
            File.WriteAllBytes(jpgPath, payload);
            Assert.True(LocalFilePreviewHelper.TryReadImageBytes(jpgPath, out var bytes, out var fmt, out var note));
            Assert.Equal("JPEG", fmt);
            Assert.Equal(payload, bytes);
            Assert.Contains("JPEG", note);

            Assert.False(LocalFilePreviewHelper.TryReadImageBytes(jpgPath, out _, out _, out var tooBigNote, maxBytes: 4));
            Assert.Contains("exceeds preview limit", tooBigNote, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
