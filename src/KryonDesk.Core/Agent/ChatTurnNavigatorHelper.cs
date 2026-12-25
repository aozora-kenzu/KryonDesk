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

// Helper pembangun indeks navigasi turn (titik-titik sisi kiri ChatView) dan pembersih cuplikan preview Markdown
public static partial class ChatTurnNavigatorHelper
{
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
