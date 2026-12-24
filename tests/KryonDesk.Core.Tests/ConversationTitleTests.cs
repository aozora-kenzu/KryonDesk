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
