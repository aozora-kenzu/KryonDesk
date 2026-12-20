using System.Text;
using System.Text.RegularExpressions;

namespace KryonDesk.Core.Markdown;

public enum MdBlockKind
{
    Paragraph,
    Heading,
    CodeBlock,
    BulletList,
    OrderedList,
    Quote,
    Rule,
    Table
}

public sealed class MdBlock
{
    public MdBlockKind Kind { get; set; }
    public int Level { get; set; }
    public string Language { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public List<string> Items { get; set; } = [];
    public List<List<string>> TableRows { get; set; } = [];
}

public enum MdInlineKind
{
    Text,
    Bold,
    Italic,
    Code,
    Link,
    FileRef
}

public sealed class MdInline
{
    public MdInlineKind Kind { get; set; }
    public string Text { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
}

// Parser Markdown ringan menjadi blok & inline bertipe untuk dirender native di Avalonia
public static partial class MarkdownParser
{
    public static List<MdBlock> ParseBlocks(string? markdown)
    {
        var blocks = new List<MdBlock>();
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return blocks;
        }

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var i = 0;

        while (i < lines.Length)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            if (string.IsNullOrWhiteSpace(trimmed))
            {
                i++;
                continue;
            }

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                var lang = trimmed[3..].Trim();
                var code = new StringBuilder();
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    code.AppendLine(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++;
                blocks.Add(new MdBlock
                {
                    Kind = MdBlockKind.CodeBlock,
                    Language = lang,
                    Text = code.ToString().TrimEnd('\r', '\n')
                });
                continue;
            }

            if (trimmed is "---" or "***" or "___")
            {
                blocks.Add(new MdBlock { Kind = MdBlockKind.Rule });
                i++;
                continue;
            }

            var headingMatch = HeadingRegex().Match(trimmed);
            if (headingMatch.Success)
            {
                blocks.Add(new MdBlock
                {
                    Kind = MdBlockKind.Heading,
                    Level = headingMatch.Groups[1].Value.Length,
                    Text = headingMatch.Groups[2].Value.Trim()
                });
                i++;
                continue;
            }

            if (trimmed.StartsWith('|') && i + 1 < lines.Length && TableSepRegex().IsMatch(lines[i + 1].Trim()))
            {
                var rows = new List<List<string>> { SplitTableRow(trimmed) };
                i += 2;
                while (i < lines.Length && lines[i].Trim().StartsWith('|'))
                {
                    rows.Add(SplitTableRow(lines[i].Trim()));
                    i++;
                }
                blocks.Add(new MdBlock { Kind = MdBlockKind.Table, TableRows = rows });
                continue;
            }

            if (trimmed.StartsWith("> ", StringComparison.Ordinal) || trimmed == ">")
            {
                var quote = new StringBuilder();
                while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
                {
                    var qLine = lines[i].TrimStart();
                    quote.AppendLine(qLine.Length > 1 ? qLine[1..].TrimStart() : string.Empty);
                    i++;
                }
                blocks.Add(new MdBlock { Kind = MdBlockKind.Quote, Text = quote.ToString().TrimEnd() });
                continue;
            }

            if (BulletRegex().IsMatch(line))
            {
                var items = new List<string>();
                while (i < lines.Length && BulletRegex().IsMatch(lines[i]))
                {
                    items.Add(BulletRegex().Replace(lines[i], string.Empty).Trim());
                    i++;
                }
                blocks.Add(new MdBlock { Kind = MdBlockKind.BulletList, Items = items });
                continue;
            }

            if (OrderedRegex().IsMatch(line))
            {
                var items = new List<string>();
                while (i < lines.Length && OrderedRegex().IsMatch(lines[i]))
                {
                    items.Add(OrderedRegex().Replace(lines[i], string.Empty).Trim());
                    i++;
                }
                blocks.Add(new MdBlock { Kind = MdBlockKind.OrderedList, Items = items });
                continue;
            }

            var para = new StringBuilder(trimmed);
            i++;
            while (i < lines.Length)
            {
                var next = lines[i].Trim();
                if (string.IsNullOrWhiteSpace(next)
                    || next.StartsWith("```", StringComparison.Ordinal)
                    || next.StartsWith('>')
                    || HeadingRegex().IsMatch(next)
                    || BulletRegex().IsMatch(lines[i])
                    || OrderedRegex().IsMatch(lines[i])
                    || next is "---" or "***" or "___")
                {
                    break;
                }
                para.Append(' ').Append(next);
                i++;
            }
            blocks.Add(new MdBlock { Kind = MdBlockKind.Paragraph, Text = para.ToString() });
        }

        return blocks;
    }

    public static List<MdInline> ParseInlines(string text)
    {
        var result = new List<MdInline>();
        if (string.IsNullOrEmpty(text))
        {
            return result;
        }

        var pos = 0;
        foreach (Match m in InlineRegex().Matches(text))
        {
            if (m.Index > pos)
            {
                result.Add(new MdInline { Kind = MdInlineKind.Text, Text = text[pos..m.Index] });
            }

            if (m.Groups["code"].Success)
            {
                result.Add(new MdInline { Kind = MdInlineKind.Code, Text = m.Groups["code"].Value });
            }
            else if (m.Groups["linkText"].Success)
            {
                var label = m.Groups["linkText"].Value;
                var url = m.Groups["linkUrl"].Value;
                if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase) || IsLikelyFilePath(label))
                {
                    result.Add(new MdInline { Kind = MdInlineKind.FileRef, Text = label, Target = url });
                }
                else
                {
                    result.Add(new MdInline { Kind = MdInlineKind.Link, Text = label, Target = url });
                }
            }
            else if (m.Groups["bold"].Success)
            {
                result.Add(new MdInline { Kind = MdInlineKind.Bold, Text = m.Groups["bold"].Value });
            }
            else if (m.Groups["italic"].Success)
            {
                result.Add(new MdInline { Kind = MdInlineKind.Italic, Text = m.Groups["italic"].Value });
            }

            pos = m.Index + m.Length;
        }

        if (pos < text.Length)
        {
            result.Add(new MdInline { Kind = MdInlineKind.Text, Text = text[pos..] });
        }

        return result;
    }

    private static bool IsLikelyFilePath(string s)
        => s.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".py", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".yml", StringComparison.OrdinalIgnoreCase);

    private static List<string> SplitTableRow(string row)
    {
        var inner = row.Trim().Trim('|');
        return [.. inner.Split('|').Select(c => c.Trim())];
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\s*[-*+]\s+")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"^\s*\d+\.\s+")]
    private static partial Regex OrderedRegex();

    [GeneratedRegex(@"^\|[\s:|-]+\|$")]
    private static partial Regex TableSepRegex();

    [GeneratedRegex(@"`(?<code>[^`]+)`|\[(?<linkText>[^\]]+)\]\((?<linkUrl>[^)]+)\)|\*\*(?<bold>[^*]+)\*\*|\*(?<italic>[^*\s][^*]*)\*")]
    private static partial Regex InlineRegex();
}
