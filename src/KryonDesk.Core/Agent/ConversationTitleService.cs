using System.Text;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;

namespace KryonDesk.Core.Agent;

// Layanan pembuat judul sesi chat otomatis (Hybrid: inline hidden tag untuk CLI hemat kuota, background AI untuk BYOK, dan smart local fallback)
public static partial class ConversationTitleService
{
    public const int DefaultMaxTitleLength = 52;

    public const string InlineTitleInstruction =
        "[Session Title Instruction: On the very first line of your response, output a concise 3-6 word topic title in the same language as the user's message wrapped in <session_title>Title Here</session_title> (plain text only, no quotes or markdown), then immediately write your normal answer on the next line.]";

    private static readonly Regex[] LeadingFillerPatterns =
    [
        // Pembuka basa-basi Bahasa Indonesia
        new(@"^(?:halo|hai|hi|hello|hey|selamat\s+(?:pagi|siang|sore|malam))[\s,!.:-]+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^(?:saya|aku|gue|gw)\s+(?:ingin|mau|hendak)\s+(?:bertanya|tanya|minta\s+tolong|minta|meminta)[\s,:;-]*", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^(?:permisi|maaf|mohon\s+bantuan(?:nya)?|minta\s+tolong)[\s,:;-]*", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^(?:bisa(?:kah)?\s+)?(?:tolong|coba|bantu(?:\s+saya)?|mohon)\s+(?:anda\s+|kamu\s+)?", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^(?:tolong|coba)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^(?:apakah\s+bisa|bagaimana\s+cara(?:nya)?|gimana\s+cara(?:nya)?|kenapa|mengapa)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        // Pembuka basa-basi Bahasa Inggris
        new(@"^(?:please|pls|kindly)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^(?:can|could|would)\s+you\s+(?:please\s+)?(?:help\s+me\s+)?", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^(?:i\s+want\s+to\s+ask|i\s+have\s+a\s+question|help\s+me\s+to|help\s+me)[\s,:;-]*", RegexOptions.IgnoreCase | RegexOptions.Compiled)
    ];

    public static string SanitizeTitle(string? raw, int maxLength = DefaultMaxTitleLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        // Ambil baris pertama yang non-kosong
        var firstLine = raw
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? string.Empty;

        if (string.IsNullOrWhiteSpace(firstLine))
        {
            return string.Empty;
        }

        // Hapus tag XML sisa, markdown heading/bullet/bold/code, serta prefix "Title:" / "Judul:"
        var cleaned = XmlTagRegex().Replace(firstLine, " ");
        cleaned = MarkdownLeadRegex().Replace(cleaned, string.Empty);
        cleaned = TitlePrefixRegex().Replace(cleaned, string.Empty);
        cleaned = cleaned.Replace("**", string.Empty)
                         .Replace("__", string.Empty)
                         .Replace("`", string.Empty);
        cleaned = WhitespaceRegex().Replace(cleaned, " ").Trim();
        cleaned = cleaned.Trim('"', '\'', '“', '”', '‘', '’', '*', '_', '-', '—', '–', ':', ';', '.', ' ');

        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return string.Empty;
        }

        return TruncateAtWordBoundary(cleaned, maxLength);
    }

    public static string BuildSmartFallbackTitle(
        string? userPrompt,
        string? assistantReply = null,
        string? fallbackAttachmentLabel = null,
        int maxLength = DefaultMaxTitleLength)
    {
        var promptLine = ExtractFirstMeaningfulLine(userPrompt);
        if (!string.IsNullOrWhiteSpace(promptLine))
        {
            // Hapus mention @connector di awal hanya bila masih ada teks topik di belakangnya
            var withoutMention = LeadingMentionRegex().Replace(promptLine, string.Empty).Trim();
            var working = string.IsNullOrWhiteSpace(withoutMention) ? promptLine : withoutMention;

            // Bersihkan pembuka basa-basi secara berurutan (maks 3 lapis)
            for (var pass = 0; pass < 3; pass++)
            {
                var before = working;
                foreach (var pattern in LeadingFillerPatterns)
                {
                    var next = pattern.Replace(working, string.Empty).Trim();
                    if (next.Length >= 8)
                    {
                        working = next;
                    }
                }
                if (string.Equals(before, working, StringComparison.Ordinal))
                {
                    break;
                }
            }

            // Jika masih mengandung koma/titik dua pemisah klausa panjang, potong bila bagian depan sudah cukup deskriptif
            working = working.TrimEnd('?', '!', '.', ',', ';', ':');
            var sanitized = SanitizeTitle(working, maxLength);
            if (!string.IsNullOrWhiteSpace(sanitized))
            {
                return CapitalizeFirstLetter(sanitized);
            }
        }

        // Bila prompt kosong (hanya gambar/file) atau terlalu singkat, coba ambil heading utama dari balasan AI
        var heading = ExtractFirstMarkdownHeading(assistantReply);
        if (!string.IsNullOrWhiteSpace(heading))
        {
            var sanitizedHeading = SanitizeTitle(heading, maxLength);
            if (!string.IsNullOrWhiteSpace(sanitizedHeading))
            {
                return CapitalizeFirstLetter(sanitizedHeading);
            }
        }

        if (!string.IsNullOrWhiteSpace(fallbackAttachmentLabel))
        {
            var sanitizedAtt = SanitizeTitle(fallbackAttachmentLabel, maxLength);
            if (!string.IsNullOrWhiteSpace(sanitizedAtt))
            {
                return sanitizedAtt;
            }
        }

        return "New Conversation";
    }

    public static async Task<string?> GenerateTitleWithProviderAsync(
        ProviderRouter router,
        ProviderConfig provider,
        string modelId,
        string userPrompt,
        string assistantReply,
        CancellationToken ct = default)
    {
        if (provider.IsAccountBased || string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var clippedPrompt = ClipForTitleContext(userPrompt, 500);
        var clippedReply = ClipForTitleContext(assistantReply, 500);
        if (string.IsNullOrWhiteSpace(clippedPrompt) && string.IsNullOrWhiteSpace(clippedReply))
        {
            return null;
        }

        var userContent = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(clippedPrompt))
        {
            userContent.AppendLine("User message:");
            userContent.AppendLine(clippedPrompt);
        }
        if (!string.IsNullOrWhiteSpace(clippedReply))
        {
            userContent.AppendLine();
            userContent.AppendLine("Assistant reply excerpt:");
            userContent.AppendLine(clippedReply);
        }

        var request = new AiChatRequest
        {
            ModelId = modelId,
            SystemPrompt = "Generate a concise 3 to 6 word conversation title summarizing the topic. Use the same language as the user message. Output ONLY the plain title text without quotes, markdown, numbering, or trailing punctuation.",
            Messages =
            [
                new AiMessage
                {
                    Role = "user",
                    Content = userContent.ToString().Trim()
                }
            ],
            Tools = [],
            MaxTokens = 48,
            Temperature = 0.2,
            ThinkingEffort = ThinkingEffort.Low
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(14));

        var sb = new StringBuilder();
        try
        {
            await foreach (var evt in router.StreamChatAsync(provider, request, timeoutCts.Token))
            {
                if (evt.Kind == AiStreamEventKind.TextDelta && !string.IsNullOrEmpty(evt.Text))
                {
                    sb.Append(evt.Text);
                    if (sb.Length > 160)
                    {
                        break;
                    }
                }
                else if (evt.Kind == AiStreamEventKind.Error)
                {
                    return null;
                }
            }
        }
        catch
        {
            return null;
        }

        var title = SanitizeTitle(sb.ToString());
        return string.IsNullOrWhiteSpace(title) ? null : title;
    }

    private static string ExtractFirstMeaningfulLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        foreach (var rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            if (trimmed.StartsWith("```") || trimmed.StartsWith("~~~")) continue;
            return trimmed;
        }
        return string.Empty;
    }

    private static string ExtractFirstMarkdownHeading(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return string.Empty;
        var inFence = false;
        foreach (var rawLine in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("```") || trimmed.StartsWith("~~~"))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence) continue;
            if (trimmed.StartsWith('#'))
            {
                var heading = trimmed.TrimStart('#', ' ', '\t');
                if (heading.Length >= 3)
                {
                    return heading;
                }
            }
        }
        return string.Empty;
    }

    private static string ClipForTitleContext(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var normalized = WhitespaceRegex().Replace(text.Trim(), " ");
        return normalized.Length <= maxChars ? normalized : normalized[..maxChars];
    }

    private static string TruncateAtWordBoundary(string text, int maxLength)
    {
        if (maxLength <= 3 || text.Length <= maxLength)
        {
            return text;
        }

        var slice = text[..maxLength];
        var lastSpace = slice.LastIndexOf(' ');
        if (lastSpace >= maxLength / 2)
        {
            slice = slice[..lastSpace];
        }

        return slice.TrimEnd(' ', ',', ';', ':', '-', '—', '–', '.') + "...";
    }

    private static string CapitalizeFirstLetter(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var first = text[0];
        return char.IsLower(first) ? char.ToUpperInvariant(first) + text[1..] : text;
    }

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex XmlTagRegex();

    [GeneratedRegex(@"^(?:#{1,6}\s+|[-*•]\s+|\d+[.)]\s+)")]
    private static partial Regex MarkdownLeadRegex();

    [GeneratedRegex(@"^(?:title|judul|topic|topik)\s*:\s*", RegexOptions.IgnoreCase)]
    private static partial Regex TitlePrefixRegex();

    [GeneratedRegex(@"^(?:@[A-Za-z0-9_.-]+\s+)+")]
    private static partial Regex LeadingMentionRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}

// Filter streaming stateful yang menangkap tag <session_title>...</session_title> dari stream CLI (0 request ekstra)
// lalu menghapusnya dari teks balasan sebelum tampil ke user, sambil tetap aman jika tag muncul di dalam code fence.
public sealed class SessionTitleTagFilter
{
    private const string TagName = "session_title";
    private const string OpenTag = "<session_title>";
    private const string CloseTag = "</session_title>";
    private const int MaxCapturedTitleChars = 240;

    private readonly Action<string>? _onTitleDetected;
    private readonly StringBuilder _pending = new();
    private readonly StringBuilder _capturedTitle = new();
    private bool _capturingTitle;
    private bool _titleFound;
    private bool _inCodeFence;
    private char _fenceChar;
    private bool _atLineStart = true;
    private bool _hasEmittedAnyText;
    private bool _trimLeadingNewlines;

    public string? DetectedTitle { get; private set; }

    public SessionTitleTagFilter(Action<string>? onTitleDetected = null)
    {
        _onTitleDetected = onTitleDetected;
    }

    public string ProcessDelta(string? delta)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return string.Empty;
        }

        _pending.Append(delta);
        var output = new StringBuilder();

        while (_pending.Length > 0)
        {
            if (_capturingTitle)
            {
                var bufText = _pending.ToString();
                var closeIdx = bufText.IndexOf(CloseTag, StringComparison.OrdinalIgnoreCase);
                if (closeIdx >= 0)
                {
                    if (_capturedTitle.Length < MaxCapturedTitleChars)
                    {
                        var take = Math.Min(closeIdx, MaxCapturedTitleChars - _capturedTitle.Length);
                        _capturedTitle.Append(bufText, 0, take);
                    }
                    _pending.Remove(0, closeIdx + CloseTag.Length);
                    _capturingTitle = false;
                    _titleFound = true;
                    _trimLeadingNewlines = !_hasEmittedAnyText;

                    var sanitized = ConversationTitleService.SanitizeTitle(_capturedTitle.ToString());
                    if (!string.IsNullOrWhiteSpace(sanitized))
                    {
                        DetectedTitle = sanitized;
                        _onTitleDetected?.Invoke(sanitized);
                    }
                    _capturedTitle.Clear();
                    continue;
                }

                // Jika tag pembuka tidak kunjung ditutup melebihi batas wajar, hentikan penangkapan dan kembalikan isinya agar teks tidak hilang
                if (_capturedTitle.Length + bufText.Length > MaxCapturedTitleChars)
                {
                    var recovered = _capturedTitle.ToString() + bufText;
                    _capturedTitle.Clear();
                    _pending.Clear();
                    _capturingTitle = false;
                    _titleFound = true;
                    EmitText(recovered, output);
                    break;
                }

                var keepTail = CloseTag.Length - 1;
                if (bufText.Length > keepTail)
                {
                    var flushLen = bufText.Length - keepTail;
                    _capturedTitle.Append(bufText, 0, flushLen);
                    _pending.Remove(0, flushLen);
                }
                break;
            }

            if (_trimLeadingNewlines)
            {
                var removeCount = 0;
                while (removeCount < _pending.Length && _pending[removeCount] is '\r' or '\n')
                {
                    removeCount++;
                }
                if (removeCount > 0)
                {
                    _pending.Remove(0, removeCount);
                }
                if (_pending.Length == 0)
                {
                    break;
                }
                _trimLeadingNewlines = false;
            }

            // Setelah judul pertama ditemukan dan newline sesudahnya dibersihkan, langsung teruskan sisa stream tanpa overhead
            if (_titleFound)
            {
                EmitText(_pending.ToString(), output);
                _pending.Clear();
                break;
            }

            var text = _pending.ToString();
            var idx = 0;
            var emittedUntil = 0;
            var needMoreData = false;
            var switchedToCapture = false;

            while (idx < text.Length)
            {
                if (_atLineStart && (text[idx] == '`' || text[idx] == '~'))
                {
                    var ch = text[idx];
                    var runLen = 1;
                    while (idx + runLen < text.Length && text[idx + runLen] == ch)
                    {
                        runLen++;
                    }

                    if (idx + runLen == text.Length && runLen < 3)
                    {
                        EmitRange(text, emittedUntil, idx, output);
                        _pending.Remove(0, idx);
                        needMoreData = true;
                        break;
                    }

                    if (runLen >= 3)
                    {
                        if (!_inCodeFence)
                        {
                            _inCodeFence = true;
                            _fenceChar = ch;
                        }
                        else if (_fenceChar == ch)
                        {
                            _inCodeFence = false;
                            _fenceChar = '\0';
                        }
                    }

                    _atLineStart = false;
                    idx += runLen;
                    continue;
                }

                if (!_inCodeFence && text[idx] == '<')
                {
                    var rem = text.AsSpan(idx);
                    if (rem.Length < OpenTag.Length)
                    {
                        if (OpenTag.AsSpan().StartsWith(rem, StringComparison.OrdinalIgnoreCase))
                        {
                            EmitRange(text, emittedUntil, idx, output);
                            _pending.Remove(0, idx);
                            needMoreData = true;
                            break;
                        }
                    }
                    else if (rem[..OpenTag.Length].Equals(OpenTag.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        EmitRange(text, emittedUntil, idx, output);
                        _pending.Remove(0, idx + OpenTag.Length);
                        _capturingTitle = true;
                        switchedToCapture = true;
                        break;
                    }
                }

                var current = text[idx];
                if (current == '\n')
                {
                    _atLineStart = true;
                }
                else if (current != '\r' && current != ' ' && current != '\t')
                {
                    _atLineStart = false;
                }

                idx++;
            }

            if (needMoreData)
            {
                break;
            }

            if (switchedToCapture)
            {
                continue;
            }

            EmitRange(text, emittedUntil, text.Length, output);
            _pending.Clear();
            break;
        }

        return output.ToString();
    }

    public string Flush()
    {
        if (_capturingTitle)
        {
            var recovered = _capturedTitle.ToString() + _pending.ToString();
            _capturedTitle.Clear();
            _pending.Clear();
            _capturingTitle = false;
            return recovered;
        }

        if (_pending.Length == 0)
        {
            return string.Empty;
        }

        var remaining = _pending.ToString();
        _pending.Clear();
        if (!string.IsNullOrEmpty(remaining))
        {
            _hasEmittedAnyText = true;
        }
        return remaining;
    }

    private void EmitRange(string text, int start, int end, StringBuilder output)
    {
        if (end <= start) return;
        output.Append(text, start, end - start);
        _hasEmittedAnyText = true;
    }

    private void EmitText(string text, StringBuilder output)
    {
        if (string.IsNullOrEmpty(text)) return;
        output.Append(text);
        _hasEmittedAnyText = true;
    }
}
