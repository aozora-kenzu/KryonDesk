using System.Globalization;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Agent;

public sealed record ChatTurnSummary(
    int TurnNumber,
    int TotalTurns,
    string UserMessageId,
    int UserMessageIndex,
    string PromptTitle,
    string AssistantSnippet,
    DateTimeOffset Timestamp);

public sealed record ChatTurnNavNode(
    bool IsGroup,
    string GroupTitle,
    string GroupSubtitle,
    IReadOnlyList<ChatTurnSummary> Turns);

// Helper pembangun indeks navigasi turn (titik-titik sisi kiri ChatView) dan pembersih cuplikan preview Markdown
public static partial class ChatTurnNavigatorHelper
{
    public const int DefaultMaxVisibleNodes = 14;
    public const int DefaultKeepRecentSingleCount = 9;
    public const int DefaultTimeGapSplitMinutes = 120;
    private const int TargetMaxTurnsPerGroup = 18;
    [GeneratedRegex(@"<!--[\s\S]*?-->")]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"```[^\r\n]*")]
    private static partial Regex CodeFenceRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\([^\)]+\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"^\s{0,3}(#{1,6}\s+|>\s*|[-*+]\s+|\d+\.\s+)", RegexOptions.Multiline)]
    private static partial Regex LinePrefixRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    public static List<ChatTurnSummary> BuildTurns(IReadOnlyList<ChatMessage>? messages)
    {
        if (messages is null || messages.Count == 0)
        {
            return [];
        }

        var drafts = new List<(string UserId, int UserIndex, string PromptTitle, List<string> AssistantParts, DateTimeOffset Timestamp)>();

        for (var i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            if (msg.Role.Equals("user", StringComparison.OrdinalIgnoreCase))
            {
                drafts.Add((msg.Id, i, BuildPromptTitle(msg), [], msg.Timestamp));
            }
            else if (msg.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) && drafts.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(msg.Content))
                {
                    drafts[^1].AssistantParts.Add(msg.Content);
                }
            }
        }

        var total = drafts.Count;
        var result = new List<ChatTurnSummary>(total);
        for (var t = 0; t < total; t++)
        {
            var d = drafts[t];
            var combined = d.AssistantParts.Count > 0 ? string.Join(" ", d.AssistantParts) : string.Empty;
            var snippet = CleanMarkdownSnippet(combined, 180);
            result.Add(new ChatTurnSummary(
                TurnNumber: t + 1,
                TotalTurns: total,
                UserMessageId: d.UserId,
                UserMessageIndex: d.UserIndex,
                PromptTitle: d.PromptTitle,
                AssistantSnippet: snippet,
                Timestamp: d.Timestamp));
        }

        return result;
    }

    // Mengelompokkan turn lama menjadi kapsul/pill saat percakapan panjang sambil menjaga turn terbaru tetap berupa titik tunggal
    public static List<ChatTurnNavNode> BuildNavNodes(
        IReadOnlyList<ChatTurnSummary>? turns,
        string? conversationTitle = null,
        int maxVisibleNodes = DefaultMaxVisibleNodes,
        int keepRecentSingleCount = DefaultKeepRecentSingleCount,
        int timeGapSplitMinutes = DefaultTimeGapSplitMinutes)
    {
        if (turns is null || turns.Count == 0)
        {
            return [];
        }

        maxVisibleNodes = Math.Max(2, maxVisibleNodes);
        keepRecentSingleCount = Math.Clamp(keepRecentSingleCount, 1, maxVisibleNodes - 1);
        timeGapSplitMinutes = Math.Max(15, timeGapSplitMinutes);

        if (turns.Count <= maxVisibleNodes)
        {
            var singleNodes = new List<ChatTurnNavNode>(turns.Count);
            foreach (var t in turns)
            {
                singleNodes.Add(new ChatTurnNavNode(false, string.Empty, string.Empty, [t]));
            }
            return singleNodes;
        }

        var olderCount = turns.Count - keepRecentSingleCount;
        var maxGroupSlots = Math.Max(1, maxVisibleNodes - keepRecentSingleCount);

        // 1. Pecah turn lama berdasarkan jeda waktu atau pergantian tanggal lokal
        var segments = new List<List<ChatTurnSummary>>();
        var current = new List<ChatTurnSummary> { turns[0] };
        segments.Add(current);

        for (var i = 1; i < olderCount; i++)
        {
            var prev = turns[i - 1];
            var cur = turns[i];
            var isDateChange = cur.Timestamp.ToLocalTime().Date != prev.Timestamp.ToLocalTime().Date;
            var isLargeGap = (cur.Timestamp - prev.Timestamp).TotalMinutes >= timeGapSplitMinutes;
            if (isDateChange || isLargeGap)
            {
                current = new List<ChatTurnSummary> { cur };
                segments.Add(current);
            }
            else
            {
                current.Add(cur);
            }
        }

        // 2. Jika masih ada slot pill tersisa dan ada grup yang terlalu besar, bagi menjadi dua agar seimbang
        while (segments.Count < maxGroupSlots)
        {
            var largestIdx = -1;
            var largestCount = TargetMaxTurnsPerGroup;
            for (var i = 0; i < segments.Count; i++)
            {
                if (segments[i].Count > largestCount)
                {
                    largestCount = segments[i].Count;
                    largestIdx = i;
                }
            }

            if (largestIdx < 0)
            {
                break;
            }

            var seg = segments[largestIdx];
            var mid = seg.Count / 2;
            var firstHalf = seg.GetRange(0, mid);
            var secondHalf = seg.GetRange(mid, seg.Count - mid);
            segments[largestIdx] = firstHalf;
            segments.Insert(largestIdx + 1, secondHalf);
        }

        // 3. Jika jumlah segmen melebihi slot maksimum, gabungkan pasangan bersebelahan dengan total paling kecil
        while (segments.Count > maxGroupSlots)
        {
            var mergeIdx = 0;
            var minCombined = int.MaxValue;
            for (var i = 0; i < segments.Count - 1; i++)
            {
                var combined = segments[i].Count + segments[i + 1].Count;
                if (combined < minCombined)
                {
                    minCombined = combined;
                    mergeIdx = i;
                }
            }

            segments[mergeIdx].AddRange(segments[mergeIdx + 1]);
            segments.RemoveAt(mergeIdx + 1);
        }

        var nodes = new List<ChatTurnNavNode>(segments.Count + keepRecentSingleCount);
        foreach (var seg in segments)
        {
            if (seg.Count == 1)
            {
                nodes.Add(new ChatTurnNavNode(false, string.Empty, string.Empty, seg));
            }
            else
            {
                nodes.Add(new ChatTurnNavNode(
                    true,
                    BuildGroupTitle(conversationTitle, seg),
                    FormatGroupSubtitle(seg),
                    seg));
            }
        }

        for (var i = olderCount; i < turns.Count; i++)
        {
            nodes.Add(new ChatTurnNavNode(false, string.Empty, string.Empty, [turns[i]]));
        }

        return nodes;
    }

    public static string BuildGroupTitle(string? conversationTitle, IReadOnlyList<ChatTurnSummary> groupTurns)
    {
        if (!string.IsNullOrWhiteSpace(conversationTitle) &&
            !conversationTitle.Trim().Equals("New Conversation", StringComparison.OrdinalIgnoreCase))
        {
            return conversationTitle.Trim();
        }

        return groupTurns.Count > 0 ? groupTurns[0].PromptTitle : "Conversation";
    }

    public static string FormatGroupSubtitle(IReadOnlyList<ChatTurnSummary> groupTurns)
    {
        if (groupTurns.Count == 0)
        {
            return string.Empty;
        }

        var first = groupTurns[0].Timestamp.ToLocalTime();
        var last = groupTurns[^1].Timestamp.ToLocalTime();
        var turnsLabel = $"{groupTurns.Count} {(groupTurns.Count == 1 ? "turn" : "turns")}";

        if (first.Date == last.Date)
        {
            if (first.Hour == last.Hour && first.Minute == last.Minute)
            {
                return $"{first.ToString("ddd, MMM d, h:mm tt", CultureInfo.InvariantCulture)} · {turnsLabel}";
            }

            return $"{first.ToString("ddd, MMM d, h:mm tt", CultureInfo.InvariantCulture)} – {last.ToString("h:mm tt", CultureInfo.InvariantCulture)} · {turnsLabel}";
        }

        return $"{first.ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture)} – {last.ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture)} · {turnsLabel}";
    }

    public static string CleanMarkdownSnippet(string? markdown, int maxChars = 180)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var text = HtmlCommentRegex().Replace(markdown, " ");
        text = CodeFenceRegex().Replace(text, " ");
        text = MarkdownLinkRegex().Replace(text, "$1");
        text = LinePrefixRegex().Replace(text, string.Empty);
        text = text
            .Replace("**", string.Empty, StringComparison.Ordinal)
            .Replace("__", string.Empty, StringComparison.Ordinal)
            .Replace("~~", string.Empty, StringComparison.Ordinal)
            .Replace("`", string.Empty, StringComparison.Ordinal);
        text = WhitespaceRegex().Replace(text, " ").Trim();

        if (maxChars > 3 && text.Length > maxChars)
        {
            return text[..(maxChars - 3)].TrimEnd() + "...";
        }

        return text;
    }

    private static string BuildPromptTitle(ChatMessage userMsg)
    {
        var cleaned = CleanMarkdownSnippet(userMsg.Content, 72);
        if (!string.IsNullOrWhiteSpace(cleaned))
        {
            return cleaned;
        }

        if (userMsg.Attachments.Count == 1)
        {
            var att = userMsg.Attachments[0];
            var prefix = att.Kind == AttachmentKind.Image ? "[Image] " : string.Empty;
            var label = string.IsNullOrWhiteSpace(att.Label) ? "Attachment" : att.Label.Trim();
            return CleanMarkdownSnippet(prefix + label, 72);
        }

        if (userMsg.Attachments.Count > 1)
        {
            return $"{userMsg.Attachments.Count} attachments";
        }

        return "Prompt";
    }
}
