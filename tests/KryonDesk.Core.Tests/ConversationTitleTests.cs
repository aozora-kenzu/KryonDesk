using System.Text;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Models;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class ConversationTitleTests
{
    [Fact]
    public void SessionTitleTagFilter_CapturesTitleAcrossChunks_StripsTagAndLeadingNewlines()
    {
        string? detected = null;
        var filter = new SessionTitleTagFilter(t => detected = t);

        var chunks = new[]
        {
            "<session_",
            "title>Format Template AGENTS.md",
            "</session_title>\r\n\r\nBerikut adalah template AGENTS.md yang siap dipakai."
        };

        var sb = new StringBuilder();
        foreach (var chunk in chunks)
        {
            sb.Append(filter.ProcessDelta(chunk));
        }
        sb.Append(filter.Flush());

        Assert.Equal("Format Template AGENTS.md", detected);
        Assert.Equal("Format Template AGENTS.md", filter.DetectedTitle);
        Assert.Equal("Berikut adalah template AGENTS.md yang siap dipakai.", sb.ToString());
    }

    [Fact]
    public void SessionTitleTagFilter_PreservesExampleTagInsideCodeFence()
    {
        string? detected = null;
        var filter = new SessionTitleTagFilter(t => detected = t);

        const string input = """
            ```xml
            <session_title>Contoh di dalam kode</session_title>
            ```
            Selesai.
            """;

        var output = filter.ProcessDelta(input) + filter.Flush();
        Assert.Null(detected);
        Assert.Contains("<session_title>Contoh di dalam kode</session_title>", output);
    }

    [Fact]
    public void SessionTitleTagFilter_RecoversTextIfTagNeverClosed()
    {
        string? detected = null;
        var filter = new SessionTitleTagFilter(t => detected = t);

        var output = filter.ProcessDelta("<session_title>Judul tanpa penutup") + filter.Flush();
        Assert.Null(detected);
        Assert.Equal("Judul tanpa penutup", output);
    }

    [Fact]
    public void SessionTitleTagFilter_StripsRepeatedTagsAcrossSegmentsAndToolBreaks_KeepsFirstTitle()
    {
        var detectedTitles = new List<string>();
        var filter = new SessionTitleTagFilter(t => detectedTitles.Add(t));

        var seg1 = filter.ProcessDelta("<session_title>Review Bug dan UX</session_title>\nSaya akan memeriksa seluruh kode.")
                   + filter.FlushSegment();
        var seg2 = filter.ProcessDelta("Memeriksa beberapa file tambahan.")
                   + filter.FlushSegment();
        var seg3 = filter.ProcessDelta("<session_title>Review Bug dan UX</session_title>\r\n\r\nBerikut adalah temuan bug utama.")
                   + filter.Flush();

        Assert.Single(detectedTitles);
        Assert.Equal("Review Bug dan UX", detectedTitles[0]);
        Assert.Equal("Saya akan memeriksa seluruh kode.", seg1);
        Assert.Equal("Memeriksa beberapa file tambahan.", seg2);
        Assert.Equal("Berikut adalah temuan bug utama.", seg3);
    }

    [Fact]
    public void SessionTitleTagFilter_StripsRepeatedTagsInSameStream_AndTagVariants()
    {
        var detectedTitles = new List<string>();
        var filter = new SessionTitleTagFilter(t => detectedTitles.Add(t));

        var chunks = new[]
        {
            "<session_title lang=\"id\">Audit Keamanan</session_title >\nParagraf pertama.\n\n",
            "<session_",
            "title>Audit Ulang</session_",
            "title>\n\nParagraf kedua.\n</session_title>\nParagraf ketiga."
        };

        var sb = new StringBuilder();
        foreach (var c in chunks)
        {
            sb.Append(filter.ProcessDelta(c));
        }
        sb.Append(filter.Flush());

        Assert.Single(detectedTitles);
        Assert.Equal("Audit Keamanan", detectedTitles[0]);
        Assert.Equal("Paragraf pertama.\n\nParagraf kedua.\nParagraf ketiga.", sb.ToString());
    }

    [Fact]
    public void SessionTitleTagFilter_PreservesInlineCodeTag_AndDoesNotBreakSubsequentLines()
    {
        string? detected = null;
        var filter = new SessionTitleTagFilter(t => detected = t);

        const string input =
            "Tag `<session_title>Contoh Inline</session_title>` dipakai untuk judul.\n" +
            "Baris dengan backtick tak tertutup `foo\n" +
            "<session_title>Judul Asli</session_title>\n" +
            "Isi jawaban.";

        var output = filter.ProcessDelta(input) + filter.Flush();

        Assert.Equal("Judul Asli", detected);
        Assert.Contains("`<session_title>Contoh Inline</session_title>`", output);
        Assert.DoesNotContain("<session_title>Judul Asli</session_title>", output);
        Assert.EndsWith("Isi jawaban.", output);
    }

    [Fact]
    public void SessionTitleTagFilter_PreservesUnrelatedSimilarTags()
    {
        var filter = new SessionTitleTagFilter();
        const string input = "<session_title_extra>Tetap tampil</session_title_extra>";
        var output = filter.ProcessDelta(input) + filter.Flush();
        Assert.Equal(input, output);
    }

    [Fact]
    public void ConversationTitleService_SanitizesQuotesMarkdownAndPrefixes()
    {
        Assert.Equal("Optimasi Memori Avalonia UI", ConversationTitleService.SanitizeTitle("Title: \"**Optimasi Memori Avalonia UI**.\""));
        Assert.Equal("Integrasi OAuth GitHub", ConversationTitleService.SanitizeTitle("# Judul: `Integrasi OAuth GitHub`\nBaris kedua diabaikan"));
        Assert.Equal(string.Empty, ConversationTitleService.SanitizeTitle("   \n  "));
    }

    [Fact]
    public void ConversationTitleService_BuildSmartFallbackTitle_StripsIndonesianAndEnglishFillers()
    {
        var idTitle = ConversationTitleService.BuildSmartFallbackTitle(
            "saya ingin bertanya, apakah KryonDesk bisa dibuat versi CLI-nya?");
        Assert.StartsWith("Apakah KryonDesk bisa dibuat versi CLI", idTitle);
        Assert.DoesNotContain("saya ingin bertanya", idTitle, StringComparison.OrdinalIgnoreCase);

        var idCmd = ConversationTitleService.BuildSmartFallbackTitle(
            "@GitHub tolong periksa ada berapa repo saya di akun utama");
        Assert.Equal("Periksa ada berapa repo saya di akun utama", idCmd);

        var enTitle = ConversationTitleService.BuildSmartFallbackTitle(
            "Can you please help me refactor the OAuth token refresh flow?");
        Assert.Equal("Refactor the OAuth token refresh flow", enTitle);
    }

    [Fact]
    public void ConversationTitleService_BuildSmartFallbackTitle_UsesAssistantHeadingWhenPromptEmpty()
    {
        var fromHeading = ConversationTitleService.BuildSmartFallbackTitle(
            userPrompt: "",
            assistantReply: "# Analisis Error Build C#\n\nDetail error ada di bawah.",
            fallbackAttachmentLabel: "Screenshot 20:10:00.png");

        Assert.Equal("Analisis Error Build C#", fromHeading);

        var fromAttachment = ConversationTitleService.BuildSmartFallbackTitle(
            userPrompt: "",
            assistantReply: "Ini gambar antarmuka pengaturan aplikasi.",
            fallbackAttachmentLabel: "Screenshot 20:10:00.png");

        Assert.Equal("Screenshot 20:10:00.png", fromAttachment);
    }

    [Fact]
    public void AppSettingsAndConversationRecord_HaveExpectedAutoTitleDefaults()
    {
        var settings = new AppSettings();
        Assert.True(settings.AutoGenerateTitles);

        var record = new ConversationRecord();
        Assert.False(record.HasCustomTitle);
    }
}
