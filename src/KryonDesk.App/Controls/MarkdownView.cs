using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using KryonDesk.Core.Markdown;

namespace KryonDesk.App.Controls;

// Renderer Markdown native Avalonia berbasis AST Markdig (CommonMark + GFM: nested list, task list, tabel scrollable, nested inline)
public sealed class MarkdownView : UserControl
{
    public static readonly StyledProperty<string> SourceProperty =
        AvaloniaProperty.Register<MarkdownView, string>(nameof(Source), defaultValue: string.Empty);

    public string Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    private readonly StackPanel _root = new() { Spacing = 10 };

    static MarkdownView()
    {
        SourceProperty.Changed.AddClassHandler<MarkdownView>((view, _) => view.Rebuild());
    }

    public MarkdownView()
    {
        Content = _root;
    }

    private void Rebuild()
    {
        _root.Children.Clear();
        var blocks = MarkdownParser.ParseBlocks(Source);
        var mono = Application.Current?.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default;
        RenderBlocks(blocks, _root, mono, 13);
    }

    private void RenderBlocks(IEnumerable<MdBlock> blocks, StackPanel target, FontFamily mono, double baseSize)
    {
        foreach (var block in blocks)
        {
            switch (block.Kind)
            {
                case MdBlockKind.Heading:
                {
                    var headingSize = block.Level switch
                    {
                        1 => 17.0,
                        2 => 15.0,
                        3 => 13.5,
                        _ => baseSize
                    };
                    var inlines = block.Inlines.Count > 0 ? block.Inlines : MarkdownParser.ParseInlines(block.Text);
                    var headingControl = CreateInlineText(inlines, mono, headingSize, FontWeight.SemiBold, "#f3f4f6");
                    headingControl.Margin = new Thickness(0, block.Level <= 2 ? 4 : 2, 0, 0);
                    target.Children.Add(headingControl);
                    break;
                }

                case MdBlockKind.Paragraph:
                {
                    var inlines = block.Inlines.Count > 0 ? block.Inlines : MarkdownParser.ParseInlines(block.Text);
                    target.Children.Add(CreateInlineText(inlines, mono, baseSize, FontWeight.Normal, "#e5e7eb"));
                    break;
                }

                case MdBlockKind.Quote:
                {
                    var quotePanel = new StackPanel { Spacing = 6 };
                    if (block.QuoteChildren.Count > 0)
                    {
                        RenderBlocks(block.QuoteChildren, quotePanel, mono, Math.Max(11.5, baseSize - 0.5));
                    }
                    else
                    {
                        quotePanel.Children.Add(CreateInlineText(MarkdownParser.ParseInlines(block.Text), mono, Math.Max(11.5, baseSize - 0.5), FontWeight.Normal, "#a1a1aa"));
                    }

                    target.Children.Add(new Border
                    {
                        BorderBrush = new SolidColorBrush(Color.Parse("#3f3f4d")),
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        Background = new SolidColorBrush(Color.Parse("#111115")),
                        CornerRadius = new CornerRadius(0, 6, 6, 0),
                        Padding = new Thickness(12, 8),
                        Child = quotePanel
                    });
                    break;
                }

                case MdBlockKind.Rule:
                    target.Children.Add(new Border
                    {
                        Height = 1,
                        Background = new SolidColorBrush(Color.Parse("#24242a")),
                        Margin = new Thickness(0, 4)
                    });
                    break;

                case MdBlockKind.BulletList:
                case MdBlockKind.OrderedList:
                    target.Children.Add(CreateList(block, mono, baseSize));
                    break;

                case MdBlockKind.CodeBlock:
                    target.Children.Add(CreateCodeBlock(block, mono));
                    break;

                case MdBlockKind.Table:
                    target.Children.Add(CreateTable(block, mono));
                    break;
            }
        }
    }

    private StackPanel CreateList(MdBlock block, FontFamily mono, double baseSize)
    {
        var listPanel = new StackPanel { Spacing = 5, Margin = new Thickness(6, 0, 0, 0) };
        var isOrdered = block.Kind == MdBlockKind.OrderedList;

        foreach (var item in block.ListItems)
        {
            var markerWidth = isOrdered ? Math.Max(24, item.Marker.Length * 8 + 8) : 18;
            var row = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(markerWidth, GridUnitType.Pixel),
                    new ColumnDefinition(1, GridUnitType.Star)
                }
            };

            string markerText;
            string markerColor;
            if (item.IsTaskChecked.HasValue)
            {
                markerText = item.IsTaskChecked.Value ? "✓" : "☐";
                markerColor = item.IsTaskChecked.Value ? "#34d399" : "#71717a";
            }
            else
            {
                markerText = item.Marker;
                markerColor = "#71717a";
            }

            row.Children.Add(new TextBlock
            {
                Text = markerText,
                Foreground = new SolidColorBrush(Color.Parse(markerColor)),
                FontFamily = mono,
                FontSize = isOrdered ? Math.Max(11.5, baseSize - 0.5) : baseSize,
                FontWeight = item.IsTaskChecked == true ? FontWeight.Bold : FontWeight.Normal,
                Margin = new Thickness(0, 1, 0, 0)
            });

            var contentPanel = new StackPanel { Spacing = 5 };
            RenderBlocks(item.Children, contentPanel, mono, baseSize);
            Grid.SetColumn(contentPanel, 1);
            row.Children.Add(contentPanel);
            listPanel.Children.Add(row);
        }

        return listPanel;
    }

    private static SelectableTextBlock CreateInlineText(
        IEnumerable<MdInline> parts,
        FontFamily mono,
        double size,
        FontWeight baseWeight,
        string baseColorHex)
    {
        var tb = new SelectableTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontFamily = mono,
            FontSize = size,
            FontWeight = baseWeight,
            Foreground = new SolidColorBrush(Color.Parse(baseColorHex)),
            LineHeight = size * 1.55
        };

        var inlines = tb.Inlines!;
        var baseColor = new SolidColorBrush(Color.Parse(baseColorHex));
        var boldColor = new SolidColorBrush(Color.Parse("#f3f4f6"));
        var codeBg = new SolidColorBrush(Color.Parse("#16161e"));
        var codeFg = new SolidColorBrush(Color.Parse("#93c5fd"));
        var fileBg = new SolidColorBrush(Color.Parse("#15151e"));
        var fileFg = new SolidColorBrush(Color.Parse("#7dd3fc"));
        var linkFg = new SolidColorBrush(Color.Parse("#60a5fa"));

        foreach (var part in parts)
        {
            if (part.Kind == MdInlineKind.LineBreak)
            {
                inlines.Add(new LineBreak());
                continue;
            }

            var displayText = part.IsCode || part.IsFileRef ? $"\u2009{part.Text}\u2009" : part.Text;
            var run = new Run(displayText)
            {
                FontFamily = mono,
                FontWeight = part.IsBold ? FontWeight.Bold : (part.IsFileRef ? FontWeight.Medium : baseWeight),
                FontStyle = part.IsItalic ? FontStyle.Italic : FontStyle.Normal,
                Foreground = part.IsFileRef ? fileFg
                    : part.IsCode ? codeFg
                    : part.IsLink ? linkFg
                    : part.IsBold ? boldColor
                    : baseColor
            };

            if (part.IsFileRef)
            {
                run.Background = fileBg;
            }
            else if (part.IsCode)
            {
                run.Background = codeBg;
            }

            if (part.IsStrikethrough && part.IsLink)
            {
                run.TextDecorations = [.. TextDecorations.Strikethrough, .. TextDecorations.Underline];
            }
            else if (part.IsStrikethrough)
            {
                run.TextDecorations = TextDecorations.Strikethrough;
            }
            else if (part.IsLink)
            {
                run.TextDecorations = TextDecorations.Underline;
            }

            inlines.Add(run);
        }

        return tb;
    }

    private Border CreateCodeBlock(MdBlock block, FontFamily mono)
    {
        var copyText = new TextBlock { Text = "Copy", FontFamily = mono, FontSize = 11, Foreground = new SolidColorBrush(Color.Parse("#9a9aa6")) };
        var copyBtn = new Button
        {
            Padding = new Thickness(8, 3),
            CornerRadius = new CornerRadius(6),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new SvgIcon { IconName = "copy", Width = 12, Height = 12, Foreground = new SolidColorBrush(Color.Parse("#9a9aa6")) },
                    copyText
                }
            }
        };
        copyBtn.Click += async (_, _) =>
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is not null)
            {
                await top.Clipboard.SetTextAsync(block.Text);
                copyText.Text = "Copied";
                await Task.Delay(1400);
                copyText.Text = "Copy";
            }
        };

        var header = new DockPanel
        {
            Margin = new Thickness(12, 6, 8, 6),
            Children = { copyBtn }
        };
        DockPanel.SetDock(copyBtn, Dock.Right);
        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(block.Language) ? "code" : block.Language,
            FontFamily = mono,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.Parse("#71717a")),
            VerticalAlignment = VerticalAlignment.Center
        });

        var defaultCodeFg = new SolidColorBrush(Color.Parse("#e5e7eb"));
        var codeBlockText = new SelectableTextBlock
        {
            FontFamily = mono,
            FontSize = 12,
            Foreground = defaultCodeFg
        };

        var highlighted = CodeSyntaxHighlighter.HighlightCode(block.Text, block.Language);
        if (highlighted is not null && highlighted.Count > 0)
        {
            var inlines = codeBlockText.Inlines ??= [];
            for (var rowIdx = 0; rowIdx < highlighted.Count; rowIdx++)
            {
                if (rowIdx > 0)
                {
                    inlines.Add(new LineBreak());
                }

                var row = highlighted[rowIdx];
                foreach (var tok in row)
                {
                    IBrush fg = defaultCodeFg;
                    if (!string.IsNullOrWhiteSpace(tok.ColorHex))
                    {
                        try { fg = SolidColorBrush.Parse(tok.ColorHex); }
                        catch { fg = defaultCodeFg; }
                    }

                    inlines.Add(new Run(tok.Text)
                    {
                        Foreground = fg,
                        FontWeight = tok.IsBold ? FontWeight.SemiBold : FontWeight.Normal,
                        FontStyle = tok.IsItalic ? FontStyle.Italic : FontStyle.Normal
                    });
                }
            }
        }
        else
        {
            codeBlockText.Text = block.Text;
        }

        var body = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            AllowAutoHide = false,
            Padding = new Thickness(12, 10, 12, 10),
            Content = codeBlockText
        };

        return new Border
        {
            Margin = new Thickness(0, 2, 0, 2),
            Background = new SolidColorBrush(Color.Parse("#0d0d10")),
            BorderBrush = new SolidColorBrush(Color.Parse("#24242a")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = new StackPanel
            {
                Children =
                {
                    header,
                    new Border { Height = 1, Background = new SolidColorBrush(Color.Parse("#1f1f26")) },
                    body
                }
            }
        };
    }

    private static Border CreateTable(MdBlock block, FontFamily mono)
    {
        if (block.TableRows.Count == 0) return new Border();

        var grid = new Grid();
        var cols = block.TableRows.Max(r => r.Count);
        for (var c = 0; c < cols; c++)
        {
            var maxLen = block.TableRows
                .Select(r => c < r.Count ? r[c].Length : 0)
                .DefaultIfEmpty(0)
                .Max();

            if (maxLen <= 14)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            }
            else
            {
                var weight = Math.Clamp(maxLen / 24.0, 1.0, 3.0);
                grid.ColumnDefinitions.Add(new ColumnDefinition(weight, GridUnitType.Star) { MinWidth = 120 });
            }
        }

        for (var r = 0; r < block.TableRows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var isHeader = r == 0;
            for (var c = 0; c < cols; c++)
            {
                var hasPreparsed = r < block.TableCellInlines.Count && c < block.TableCellInlines[r].Count;
                var cellInlines = hasPreparsed
                    ? block.TableCellInlines[r][c]
                    : MarkdownParser.ParseInlines(c < block.TableRows[r].Count ? block.TableRows[r][c] : string.Empty);

                var cell = new Border
                {
                    Background = new SolidColorBrush(Color.Parse(isHeader ? "#16161b" : "#0e0e11")),
                    BorderBrush = new SolidColorBrush(Color.Parse("#24242a")),
                    BorderThickness = new Thickness(0, 0, c < cols - 1 ? 1 : 0, r < block.TableRows.Count - 1 ? 1 : 0),
                    Padding = new Thickness(10, 6),
                    Child = CreateInlineText(cellInlines, mono, 12, isHeader ? FontWeight.SemiBold : FontWeight.Normal, isHeader ? "#f3f4f6" : "#d4d4d8")
                };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            AllowAutoHide = false,
            Content = grid
        };

        return new Border
        {
            BorderBrush = new SolidColorBrush(Color.Parse("#24242a")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = scroller
        };
    }
}
