using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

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

// Satu item list Markdown dengan dukungan penomoran asli, task list checkbox, dan blok bersarang (sub-list / code block)
public sealed class MdListItem
{
    public string Marker { get; set; } = "•";
    public bool? IsTaskChecked { get; set; }
    public List<MdBlock> Children { get; set; } = [];
}

public sealed class MdBlock
{
    public MdBlockKind Kind { get; set; }
    public int Level { get; set; }
    public string Language { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public List<MdInline> Inlines { get; set; } = [];
    public List<string> Items { get; set; } = [];
    public List<MdListItem> ListItems { get; set; } = [];
    public List<MdBlock> QuoteChildren { get; set; } = [];
    public List<List<string>> TableRows { get; set; } = [];
    public List<List<List<MdInline>>> TableCellInlines { get; set; } = [];
}

public enum MdInlineKind
{
    Text,
    Bold,
    Italic,
    Strikethrough,
    Code,
    Link,
    FileRef,
    LineBreak
}

public sealed class MdInline
{
    public MdInlineKind Kind { get; set; }
    public string Text { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public bool IsBold { get; set; }
    public bool IsItalic { get; set; }
    public bool IsStrikethrough { get; set; }
    public bool IsCode { get; set; }
    public bool IsLink { get; set; }
    public bool IsFileRef { get; set; }
}

// Parser Markdown CommonMark + GFM berbasis Markdig agar output AI (nested inline, tabel, nested list, code fence) selalu rapi
public static partial class MarkdownParser
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseEmphasisExtras()
        .UseTaskLists()
        .UseAutoLinks()
        .Build();

    public static List<MdBlock> ParseBlocks(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return [];
        }

        var doc = Markdig.Markdown.Parse(markdown, Pipeline);
        return ConvertBlocks(doc);
    }

    public static List<MdInline> ParseInlines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var doc = Markdig.Markdown.Parse(text, Pipeline);
        var result = new List<MdInline>();
        var firstParagraph = true;
        foreach (var block in doc)
        {
            if (block is ParagraphBlock pb && pb.Inline is not null)
            {
                if (!firstParagraph)
                {
                    result.Add(new MdInline { Kind = MdInlineKind.LineBreak, Text = "\n" });
                }
                firstParagraph = false;
                CollectInlines(pb.Inline, result, false, false, false, null, false, out _);
            }
        }
        return result;
    }

    private static List<MdBlock> ConvertBlocks(ContainerBlock container)
    {
        var blocks = new List<MdBlock>();

        foreach (var block in container)
        {
            switch (block)
            {
                case HeadingBlock hb:
                {
                    var inlines = new List<MdInline>();
                    if (hb.Inline is not null)
                    {
                        CollectInlines(hb.Inline, inlines, false, false, false, null, false, out _);
                    }
                    blocks.Add(new MdBlock
                    {
                        Kind = MdBlockKind.Heading,
                        Level = hb.Level,
                        Inlines = inlines,
                        Text = FlattenInlines(inlines)
                    });
                    break;
                }

                case ParagraphBlock pb:
                {
                    var inlines = new List<MdInline>();
                    if (pb.Inline is not null)
                    {
                        CollectInlines(pb.Inline, inlines, false, false, false, null, false, out _);
                    }
                    var plainText = FlattenInlines(inlines);
                    if (inlines.Count > 0 && !string.IsNullOrWhiteSpace(plainText))
                    {
                        blocks.Add(new MdBlock
                        {
                            Kind = MdBlockKind.Paragraph,
                            Inlines = inlines,
                            Text = plainText
                        });
                    }
                    break;
                }

                case FencedCodeBlock fcb:
                    blocks.Add(new MdBlock
                    {
                        Kind = MdBlockKind.CodeBlock,
                        Language = (fcb.Info ?? string.Empty).Trim(),
                        Text = ExtractCodeLines(fcb)
                    });
                    break;

                case CodeBlock cb:
                    blocks.Add(new MdBlock
                    {
                        Kind = MdBlockKind.CodeBlock,
                        Language = string.Empty,
                        Text = ExtractCodeLines(cb)
                    });
                    break;

                case ThematicBreakBlock:
                    blocks.Add(new MdBlock { Kind = MdBlockKind.Rule });
                    break;

                case QuoteBlock qb:
                {
                    var children = ConvertBlocks(qb);
                    var plain = string.Join("\n\n", children.Select(c => c.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
                    blocks.Add(new MdBlock
                    {
                        Kind = MdBlockKind.Quote,
                        QuoteChildren = children,
                        Text = plain
                    });
                    break;
                }

                case ListBlock lb:
                    blocks.Add(ConvertList(lb));
                    break;

                case Table tbl:
                    blocks.Add(ConvertTable(tbl));
                    break;

                case HtmlBlock htmlBlock:
                {
                    // Sembunyikan blok komentar HTML <!-- ... --> di luar code block (seperti preview GitHub)
                    if (htmlBlock.Type == HtmlBlockType.Comment)
                    {
                        break;
                    }

                    var raw = HtmlCommentRegex().Replace(ExtractCodeLines(htmlBlock), string.Empty).Trim();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        blocks.Add(new MdBlock
                        {
                            Kind = MdBlockKind.Paragraph,
                            Text = raw,
                            Inlines = [new MdInline { Kind = MdInlineKind.Text, Text = raw }]
                        });
                    }
                    break;
                }
            }
        }

        return blocks;
    }

    private static MdBlock ConvertList(ListBlock lb)
    {
        var mdBlock = new MdBlock
        {
            Kind = lb.IsOrdered ? MdBlockKind.OrderedList : MdBlockKind.BulletList
        };

        var orderNum = 1;
        if (lb.IsOrdered && !string.IsNullOrWhiteSpace(lb.OrderedStart) && int.TryParse(lb.OrderedStart, out var parsedStart))
        {
            orderNum = parsedStart;
        }

        foreach (var child in lb)
        {
            if (child is not ListItemBlock lib) continue;

            var childBlocks = ConvertBlocks(lib);
            bool? isTaskChecked = ExtractTaskListState(lib);

            // Hapus inline TaskList marker agar tidak tampil sebagai teks ganda
            var marker = lb.IsOrdered ? $"{orderNum++}." : "•";
            mdBlock.ListItems.Add(new MdListItem
            {
                Marker = marker,
                IsTaskChecked = isTaskChecked,
                Children = childBlocks
            });

            var firstText = childBlocks.FirstOrDefault()?.Text ?? string.Empty;
            mdBlock.Items.Add(firstText);
        }

        return mdBlock;
    }

    private static bool? ExtractTaskListState(ListItemBlock lib)
    {
        foreach (var child in lib)
        {
            if (child is ParagraphBlock pb && pb.Inline is not null)
            {
                foreach (var inline in pb.Inline)
                {
                    if (inline is TaskList task)
                    {
                        return task.Checked;
                    }
                    if (inline is LiteralInline lit && string.IsNullOrWhiteSpace(lit.Content.ToString()))
                    {
                        continue;
                    }
                    break;
                }
            }
        }
        return null;
    }

    private static MdBlock ConvertTable(Table table)
    {
        var mdBlock = new MdBlock { Kind = MdBlockKind.Table };

        foreach (var rowObj in table)
        {
            if (rowObj is not TableRow row) continue;

            var rowText = new List<string>();
            var rowInlines = new List<List<MdInline>>();

            foreach (var cellObj in row)
            {
                if (cellObj is not TableCell cell) continue;

                var cellInlines = new List<MdInline>();
                var firstPara = true;
                foreach (var cellChild in cell)
                {
                    if (cellChild is ParagraphBlock pb && pb.Inline is not null)
                    {
                        if (!firstPara)
                        {
                            cellInlines.Add(new MdInline { Kind = MdInlineKind.LineBreak, Text = "\n" });
                        }
                        firstPara = false;
                        CollectInlines(pb.Inline, cellInlines, false, false, false, null, false, out _);
                    }
                    else if (cellChild is HtmlBlock cellHtml)
                    {
                        if (cellHtml.Type != HtmlBlockType.Comment)
                        {
                            var text = HtmlCommentRegex().Replace(ExtractCodeLines(cellHtml), string.Empty).Trim();
                            if (!string.IsNullOrEmpty(text))
                            {
                                cellInlines.Add(new MdInline { Kind = MdInlineKind.Text, Text = text });
                            }
                        }
                    }
                    else if (cellChild is LeafBlock lbBlock)
                    {
                        var text = ExtractCodeLines(lbBlock).Trim();
                        if (!string.IsNullOrEmpty(text))
                        {
                            cellInlines.Add(new MdInline { Kind = MdInlineKind.Text, Text = text });
                        }
                    }
                }

                rowInlines.Add(cellInlines);
                rowText.Add(FlattenInlines(cellInlines).Trim());
            }

            mdBlock.TableRows.Add(rowText);
            mdBlock.TableCellInlines.Add(rowInlines);
        }

        return mdBlock;
    }

    private static void CollectInlines(
        ContainerInline container,
        List<MdInline> output,
        bool isBold,
        bool isItalic,
        bool isStrike,
        string? linkUrl,
        bool isFileRef,
        out bool sawTaskList)
    {
        sawTaskList = false;

        foreach (var inline in container)
        {
            switch (inline)
            {
                case TaskList:
                    sawTaskList = true;
                    break;

                case LiteralInline lit:
                {
                    var text = lit.Content.ToString();
                    if (text.Length == 0) break;
                    // Buang spasi tunggal tepat setelah checkbox task list [x] / [ ]
                    if (sawTaskList && string.IsNullOrWhiteSpace(text))
                    {
                        sawTaskList = false;
                        break;
                    }
                    if (sawTaskList)
                    {
                        text = text.TrimStart();
                        sawTaskList = false;
                    }
                    if (text.Length == 0) break;

                    AppendTextInline(output, new MdInline
                    {
                        Kind = ComputePrimaryKind(isBold, isItalic, isStrike, linkUrl is not null, isFileRef, false),
                        Text = text,
                        Target = linkUrl ?? string.Empty,
                        IsBold = isBold,
                        IsItalic = isItalic,
                        IsStrikethrough = isStrike,
                        IsLink = linkUrl is not null && !isFileRef,
                        IsFileRef = isFileRef
                    });
                    break;
                }

                case CodeInline code:
                {
                    sawTaskList = false;
                    output.Add(new MdInline
                    {
                        Kind = MdInlineKind.Code,
                        Text = code.Content,
                        Target = linkUrl ?? string.Empty,
                        IsBold = isBold,
                        IsItalic = isItalic,
                        IsStrikethrough = isStrike,
                        IsCode = true,
                        IsLink = linkUrl is not null && !isFileRef,
                        IsFileRef = isFileRef
                    });
                    break;
                }

                case EmphasisInline emp:
                {
                    sawTaskList = false;
                    var nextBold = isBold;
                    var nextItalic = isItalic;
                    var nextStrike = isStrike;

                    if (emp.DelimiterChar == '~' && emp.DelimiterCount >= 2)
                    {
                        nextStrike = true;
                    }
                    else if (emp.DelimiterChar is '*' or '_')
                    {
                        if (emp.DelimiterCount >= 2) nextBold = true;
                        else nextItalic = true;
                    }

                    CollectInlines(emp, output, nextBold, nextItalic, nextStrike, linkUrl, isFileRef, out _);
                    break;
                }

                case LinkInline link:
                {
                    sawTaskList = false;
                    var url = link.Url ?? string.Empty;
                    var labelPreview = ExtractInlinePlainText(link);
                    var isExternalWeb = TryNormalizeExternalUrl(url, out _);
                    var targetIsFile = !isExternalWeb && (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase) || IsLikelyFilePath(labelPreview));
                    var beforeCount = output.Count;
                    CollectInlines(link, output, isBold, isItalic, isStrike, url, targetIsFile, out _);
                    if (output.Count == beforeCount && !string.IsNullOrWhiteSpace(url))
                    {
                        output.Add(new MdInline
                        {
                            Kind = targetIsFile ? MdInlineKind.FileRef : MdInlineKind.Link,
                            Text = url,
                            Target = url,
                            IsBold = isBold,
                            IsItalic = isItalic,
                            IsStrikethrough = isStrike,
                            IsLink = !targetIsFile,
                            IsFileRef = targetIsFile
                        });
                    }
                    break;
                }

                case AutolinkInline auto:
                {
                    sawTaskList = false;
                    var url = auto.Url ?? string.Empty;
                    var isExternalWeb = TryNormalizeExternalUrl(url, out _);
                    var targetIsFile = !isExternalWeb && (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase) || IsLikelyFilePath(url));
                    output.Add(new MdInline
                    {
                        Kind = targetIsFile ? MdInlineKind.FileRef : MdInlineKind.Link,
                        Text = url,
                        Target = url,
                        IsBold = isBold,
                        IsItalic = isItalic,
                        IsStrikethrough = isStrike,
                        IsLink = !targetIsFile,
                        IsFileRef = targetIsFile
                    });
                    break;
                }

                case LineBreakInline:
                    sawTaskList = false;
                    output.Add(new MdInline { Kind = MdInlineKind.LineBreak, Text = "\n" });
                    break;

                case HtmlInline html:
                {
                    sawTaskList = false;
                    if (BrTagRegex().IsMatch(html.Tag))
                    {
                        output.Add(new MdInline { Kind = MdInlineKind.LineBreak, Text = "\n" });
                    }
                    else if (HtmlCommentTagRegex().IsMatch(html.Tag))
                    {
                        // Sembunyikan komentar HTML inline <!-- ... --> di luar code block
                    }
                    else
                    {
                        output.Add(new MdInline
                        {
                            Kind = ComputePrimaryKind(isBold, isItalic, isStrike, linkUrl is not null, isFileRef, false),
                            Text = html.Tag,
                            Target = linkUrl ?? string.Empty,
                            IsBold = isBold,
                            IsItalic = isItalic,
                            IsStrikethrough = isStrike,
                            IsLink = linkUrl is not null && !isFileRef,
                            IsFileRef = isFileRef
                        });
                    }
                    break;
                }

                case HtmlEntityInline entity:
                {
                    sawTaskList = false;
                    output.Add(new MdInline
                    {
                        Kind = ComputePrimaryKind(isBold, isItalic, isStrike, linkUrl is not null, isFileRef, false),
                        Text = entity.Transcoded.ToString(),
                        Target = linkUrl ?? string.Empty,
                        IsBold = isBold,
                        IsItalic = isItalic,
                        IsStrikethrough = isStrike,
                        IsLink = linkUrl is not null && !isFileRef,
                        IsFileRef = isFileRef
                    });
                    break;
                }

                case ContainerInline nested:
                    CollectInlines(nested, output, isBold, isItalic, isStrike, linkUrl, isFileRef, out _);
                    break;
            }
        }
    }

    private static void AppendTextInline(List<MdInline> output, MdInline next)
    {
        // Gabungkan teks bersebelahan dengan gaya identik agar tidak terpecah menjadi banyak Run di Avalonia
        if (output.Count > 0 && !next.IsCode && next.Kind != MdInlineKind.LineBreak)
        {
            var prev = output[^1];
            if (!prev.IsCode &&
                prev.Kind != MdInlineKind.LineBreak &&
                prev.Kind == next.Kind &&
                prev.IsBold == next.IsBold &&
                prev.IsItalic == next.IsItalic &&
                prev.IsStrikethrough == next.IsStrikethrough &&
                prev.IsLink == next.IsLink &&
                prev.IsFileRef == next.IsFileRef &&
                string.Equals(prev.Target, next.Target, StringComparison.Ordinal))
            {
                prev.Text += next.Text;
                return;
            }
        }

        output.Add(next);
    }

    private static MdInlineKind ComputePrimaryKind(bool isBold, bool isItalic, bool isStrike, bool hasLink, bool isFileRef, bool isCode)
    {
        if (isCode) return MdInlineKind.Code;
        if (isFileRef) return MdInlineKind.FileRef;
        if (hasLink) return MdInlineKind.Link;
        if (isBold) return MdInlineKind.Bold;
        if (isItalic) return MdInlineKind.Italic;
        if (isStrike) return MdInlineKind.Strikethrough;
        return MdInlineKind.Text;
    }

    private static string ExtractCodeLines(LeafBlock block)
    {
        var sb = new StringBuilder();
        var lines = block.Lines;
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(lines.Lines[i].Slice.ToString());
        }
        return sb.ToString();
    }

    private static string ExtractInlinePlainText(ContainerInline container)
    {
        var sb = new StringBuilder();
        foreach (var inline in container)
        {
            if (inline is LiteralInline lit) sb.Append(lit.Content.ToString());
            else if (inline is CodeInline code) sb.Append(code.Content);
            else if (inline is ContainerInline nested) sb.Append(ExtractInlinePlainText(nested));
        }
        return sb.ToString();
    }

    private static string FlattenInlines(IEnumerable<MdInline> inlines)
    {
        var sb = new StringBuilder();
        foreach (var item in inlines)
        {
            sb.Append(item.Kind == MdInlineKind.LineBreak ? "\n" : item.Text);
        }
        return sb.ToString();
    }

    // Validasi ketat URL eksternal yang aman dibuka di browser default (hanya http, https, dan mailto)
    public static bool TryNormalizeExternalUrl(string? rawUrl, out Uri? safeUri)
    {
        safeUri = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        var trimmed = rawUrl.Trim();
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        if (trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(uri.Host))
            {
                return false;
            }

            safeUri = uri;
            return true;
        }

        if (uri.Scheme.Equals(Uri.UriSchemeMailto, StringComparison.OrdinalIgnoreCase))
        {
            safeUri = uri;
            return true;
        }

        return false;
    }

    private static bool IsLikelyFilePath(string s)
        => s.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".jsx", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".go", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".py", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^<br\s*/?>$", RegexOptions.IgnoreCase)]
    private static partial Regex BrTagRegex();

    [GeneratedRegex(@"^<!--[\s\S]*?-->$")]
    private static partial Regex HtmlCommentTagRegex();

    [GeneratedRegex(@"<!--[\s\S]*?-->")]
    private static partial Regex HtmlCommentRegex();
}
