using System.Text.RegularExpressions;

namespace KryonDesk.Core.Agent;

// Helper auto-continuation untuk daftar bullet, checklist, dan numbered list saat menekan Shift+Enter di composer
public static partial class ComposerListHelper
{
    public static (bool Handled, string NewText, int NewCaretIndex) HandleShiftEnter(string? text, int caretIndex)
    {
        var current = text ?? string.Empty;
        var safeCaret = Math.Clamp(caretIndex, 0, current.Length);

        // Hindari ArgumentOutOfRangeException saat caret berada di indeks 0 pada teks berawalan '\n'
        var lineStart = safeCaret == 0 ? 0 : current.LastIndexOf('\n', safeCaret - 1) + 1;
        var beforeCaretOnLine = current[lineStart..safeCaret];

        var lineEnd = current.IndexOf('\n', safeCaret);
        var afterCaretOnLine = lineEnd < 0 ? current[safeCaret..] : current[safeCaret..lineEnd];
        var newline = current.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        var checklistMatch = ChecklistRegex().Match(beforeCaretOnLine);
        if (checklistMatch.Success)
        {
            var indent = checklistMatch.Groups["indent"].Value;
            var marker = checklistMatch.Groups["marker"].Value;
            var contentAfterPrefix = beforeCaretOnLine[checklistMatch.Length..];
            if (string.IsNullOrWhiteSpace(contentAfterPrefix) && string.IsNullOrWhiteSpace(afterCaretOnLine.TrimEnd('\r')))
            {
                var updated = current[..lineStart] + current[safeCaret..];
                return (true, updated, lineStart);
            }

            var insertion = $"{newline}{indent}{marker} [ ] ";
            return (true, current.Insert(safeCaret, insertion), safeCaret + insertion.Length);
        }

        var bulletMatch = BulletRegex().Match(beforeCaretOnLine);
        if (bulletMatch.Success)
        {
            var indent = bulletMatch.Groups["indent"].Value;
            var marker = bulletMatch.Groups["marker"].Value;
            var contentAfterPrefix = beforeCaretOnLine[bulletMatch.Length..];
            if (string.IsNullOrWhiteSpace(contentAfterPrefix) && string.IsNullOrWhiteSpace(afterCaretOnLine.TrimEnd('\r')))
            {
                var updated = current[..lineStart] + current[safeCaret..];
                return (true, updated, lineStart);
            }

            var insertion = $"{newline}{indent}{marker} ";
            return (true, current.Insert(safeCaret, insertion), safeCaret + insertion.Length);
        }

        var orderedMatch = OrderedRegex().Match(beforeCaretOnLine);
        if (orderedMatch.Success)
        {
            var indent = orderedMatch.Groups["indent"].Value;
            var numberRaw = orderedMatch.Groups["num"].Value;
            var delimiter = orderedMatch.Groups["delim"].Value;
            var contentAfterPrefix = beforeCaretOnLine[orderedMatch.Length..];
            if (string.IsNullOrWhiteSpace(contentAfterPrefix) && string.IsNullOrWhiteSpace(afterCaretOnLine.TrimEnd('\r')))
            {
                var updated = current[..lineStart] + current[safeCaret..];
                return (true, updated, lineStart);
            }

            if (int.TryParse(numberRaw, out var num))
            {
                var insertion = $"{newline}{indent}{num + 1}{delimiter} ";
                return (true, current.Insert(safeCaret, insertion), safeCaret + insertion.Length);
            }
        }

        return (false, current, safeCaret);
    }

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?<marker>[-*+])[ \t]+\[[ xX]\][ \t]+")]
    private static partial Regex ChecklistRegex();

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?<marker>[-*+])[ \t]+")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?<num>\d+)(?<delim>[.)])[ \t]+")]
    private static partial Regex OrderedRegex();
}
