using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using KryonDesk.Core.Markdown;

namespace KryonDesk.App.Controls;

// Renderer Markdown native Avalonia dengan code block + copy button, file pills, list, dan table
public sealed class MarkdownView : UserControl
{
    public static readonly StyledProperty<string> SourceProperty =
        AvaloniaProperty.Register<MarkdownView, string>(nameof(Source), defaultValue: string.Empty);

    public string Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    private readonly StackPanel _root = new() { Spacing = 8 };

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

        foreach (var block in blocks)
        {
            switch (block.Kind)
            {
                case MdBlockKind.Heading:
                    _root.Children.Add(CreateInlineText(block.Text, mono, block.Level switch
                    {
                        1 => 16.5,
                        2 => 14.5,
                        _ => 13.5
                    }, FontWeight.SemiBold, "#f3f4f6"));
                    break;

                case MdBlockKind.Paragraph:
                    _root.Children.Add(CreateInlineText(block.Text, mono, 13, FontWeight.Normal, "#e5e7eb"));
                    break;

                case MdBlockKind.Quote:
                    _root.Children.Add(new Border
                    {
                        BorderBrush = new SolidColorBrush(Color.Parse("#3f3f4d")),
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        Background = new SolidColorBrush(Color.Parse("#111115")),
                        CornerRadius = new CornerRadius(0, 6, 6, 0),
                        Padding = new Thickness(12, 8),
                        Child = CreateInlineText(block.Text, mono, 12.5, FontWeight.Normal, "#a1a1aa")
                    });
                    break;

                case MdBlockKind.Rule:
                    _root.Children.Add(new Border
                    {
                        Height = 1,
                        Background = new SolidColorBrush(Color.Parse("#24242a")),
                        Margin = new Thickness(0, 4)
                    });
                    break;

                case MdBlockKind.BulletList:
                    var ul = new StackPanel { Spacing = 4, Margin = new Thickness(6, 0, 0, 0) };
                    foreach (var item in block.Items)
                    {
                        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("16,*") };
                        row.Children.Add(new TextBlock
                        {
                            Text = "•",
                            Foreground = new SolidColorBrush(Color.Parse("#71717a")),
                            FontFamily = mono,
                            FontSize = 13,
                            Margin = new Thickness(0, 1, 0, 0)
                        });
                        var tb = CreateInlineText(item, mono, 13, FontWeight.Normal, "#e5e7eb");
                        Grid.SetColumn(tb, 1);
                        row.Children.Add(tb);
                        ul.Children.Add(row);
                    }
                    _root.Children.Add(ul);
                    break;

                case MdBlockKind.OrderedList:
                    var ol = new StackPanel { Spacing = 4, Margin = new Thickness(6, 0, 0, 0) };
                    for (var idx = 0; idx < block.Items.Count; idx++)
                    {
                        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*") };
                        row.Children.Add(new TextBlock
                        {
                            Text = $"{idx + 1}.",
                            Foreground = new SolidColorBrush(Color.Parse("#71717a")),
                            FontFamily = mono,
                            FontSize = 12.5,
                            Margin = new Thickness(0, 1, 0, 0)
                        });
                        var tb = CreateInlineText(block.Items[idx], mono, 13, FontWeight.Normal, "#e5e7eb");
                        Grid.SetColumn(tb, 1);
                        row.Children.Add(tb);
                        ol.Children.Add(row);
                    }
                    _root.Children.Add(ol);
                    break;

                case MdBlockKind.CodeBlock:
                    _root.Children.Add(CreateCodeBlock(block, mono));
                    break;

                case MdBlockKind.Table:
                    _root.Children.Add(CreateTable(block, mono));
                    break;
            }
        }
    }

    private static SelectableTextBlock CreateInlineText(string text, FontFamily mono, double size, FontWeight weight, string colorHex)
    {
        var tb = new SelectableTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontFamily = mono,
            FontSize = size,
            FontWeight = weight,
            Foreground = new SolidColorBrush(Color.Parse(colorHex)),
            LineHeight = size * 1.55
        };

        var inlines = tb.Inlines!;
        foreach (var part in MarkdownParser.ParseInlines(text))
        {
            switch (part.Kind)
            {
                case MdInlineKind.Text:
                    inlines.Add(new Run(part.Text));
                    break;
                case MdInlineKind.Bold:
                    inlines.Add(new Run(part.Text) { FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Color.Parse("#f3f4f6")) });
                    break;
                case MdInlineKind.Italic:
                    inlines.Add(new Run(part.Text) { FontStyle = FontStyle.Italic });
                    break;
                case MdInlineKind.Code:
                    inlines.Add(new Run($"\u2009{part.Text}\u2009")
                    {
                        Background = new SolidColorBrush(Color.Parse("#1b1b22")),
                        Foreground = new SolidColorBrush(Color.Parse("#93c5fd")),
                        FontFamily = mono
                    });
                    break;
                case MdInlineKind.FileRef:
                    inlines.Add(new Run($"\u2009{part.Text}\u2009")
                    {
                        Background = new SolidColorBrush(Color.Parse("#181822")),
                        Foreground = new SolidColorBrush(Color.Parse("#60a5fa")),
                        FontFamily = mono,
                        FontWeight = FontWeight.Medium
                    });
                    break;
                case MdInlineKind.Link:
                    inlines.Add(new Run(part.Text) { Foreground = new SolidColorBrush(Color.Parse("#60a5fa")) });
                    break;
            }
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
            Children =
            {
                copyBtn
            }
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

        var body = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Padding = new Thickness(12, 10),
            Content = new SelectableTextBlock
            {
                Text = block.Text,
                FontFamily = mono,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.Parse("#e5e7eb"))
            }
        };

        return new Border
        {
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
        var grid = new Grid();
        if (block.TableRows.Count == 0) return new Border();

        var cols = block.TableRows.Max(r => r.Count);
        for (var c = 0; c < cols; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        }

        for (var r = 0; r < block.TableRows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var isHeader = r == 0;
            for (var c = 0; c < cols; c++)
            {
                var cellText = c < block.TableRows[r].Count ? block.TableRows[r][c] : string.Empty;
                var cell = new Border
                {
                    Background = new SolidColorBrush(Color.Parse(isHeader ? "#16161b" : "#0e0e11")),
                    BorderBrush = new SolidColorBrush(Color.Parse("#24242a")),
                    BorderThickness = new Thickness(0, 0, c < cols - 1 ? 1 : 0, r < block.TableRows.Count - 1 ? 1 : 0),
                    Padding = new Thickness(10, 6),
                    Child = CreateInlineText(cellText, mono, 12, isHeader ? FontWeight.SemiBold : FontWeight.Normal, isHeader ? "#f3f4f6" : "#d4d4d8")
                };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }

        return new Border
        {
            BorderBrush = new SolidColorBrush(Color.Parse("#24242a")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = grid
        };
    }

    private static (string Badge, string Color) GetFileBadge(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".cs" => ("C#", "#34d399"),
            ".axaml" or ".xaml" => ("UI", "#60a5fa"),
            ".ts" or ".tsx" => ("TS", "#38bdf8"),
            ".js" or ".jsx" => ("JS", "#fbbf24"),
            ".py" => ("PY", "#fbbf24"),
            ".json" => ("{}", "#fbbf24"),
            ".md" => ("M↓", "#a78bfa"),
            ".ps1" => ("PS", "#60a5fa"),
            ".yml" or ".yaml" => ("Y", "#a78bfa"),
            _ => ("F", "#9a9aa6")
        };
    }
}
