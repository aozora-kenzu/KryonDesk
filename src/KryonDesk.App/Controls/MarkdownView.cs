using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using KryonDesk.Core.Markdown;

namespace KryonDesk.App.Controls;

// Renderer Markdown native Avalonia berbasis AST Markdig dengan update inkremental (tanpa flicker/lompat saat streaming)
public sealed class MarkdownView : UserControl
{
    private const int StreamingThrottleMs = 16;

    public static readonly StyledProperty<string> SourceProperty =
        AvaloniaProperty.Register<MarkdownView, string>(nameof(Source), defaultValue: string.Empty);

    public static readonly StyledProperty<bool> IsStreamingProperty =
        AvaloniaProperty.Register<MarkdownView, bool>(nameof(IsStreaming), defaultValue: false);

    public string Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public bool IsStreaming
    {
        get => GetValue(IsStreamingProperty);
        set => SetValue(IsStreamingProperty, value);
    }

    private sealed class CodeBlockState
    {
        public string LatestCodeText { get; set; } = string.Empty;
        public int HighlightVersion { get; set; }
        public bool HighlightCompleted { get; set; }
        public bool HighlightInFlight { get; set; }
    }

    private sealed class RenderedRootBlock
    {
        public MdBlock Block { get; set; } = null!;
        public Control Visual { get; set; } = null!;
        public SelectableTextBlock? InlineTextBlock { get; set; }
        public CodeBlockEditorControl? CodeEditor { get; set; }
        public CodeBlockState? CodeState { get; set; }
    }

    private readonly StackPanel _root = new() { Spacing = 10 };
    private readonly List<RenderedRootBlock> _renderedBlocks = [];
    private DispatcherTimer? _throttleTimer;
    private long _lastRebuildTickMs;
    private bool _rebuildPending;
    private CancellationTokenSource? _detachCts;

    static MarkdownView()
    {
        SourceProperty.Changed.AddClassHandler<MarkdownView>((view, _) => view.ScheduleRebuild());
        IsStreamingProperty.Changed.AddClassHandler<MarkdownView>((view, e) =>
        {
            if (e.NewValue is false)
            {
                view.FlushImmediateRebuild();
            }
        });
    }

    public MarkdownView()
    {
        Content = _root;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_rebuildPending)
        {
            FlushImmediateRebuild();
            return;
        }

        // Pulihkan syntax highlight untuk blok kode yang sempat dibatalkan saat kontrol di-detach oleh virtualisasi
        var detachCt = GetDetachToken();
        for (var i = 0; i < _renderedBlocks.Count; i++)
        {
            var entry = _renderedBlocks[i];
            if (entry.CodeEditor is not null && entry.CodeState is not null && !entry.CodeState.HighlightCompleted)
            {
                entry.CodeState.HighlightInFlight = false;
                var isLastRootBlock = i == _renderedBlocks.Count - 1;
                TryHighlightCodeBlock(entry, entry.Block.Language, detachCt, isLastRootBlock);
            }
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _throttleTimer?.Stop();
        _rebuildPending = false;
        CancelDetachCts();
        foreach (var entry in _renderedBlocks)
        {
            if (entry.CodeState is not null)
            {
                entry.CodeState.HighlightInFlight = false;
            }
        }
        base.OnDetachedFromVisualTree(e);
    }

    private CancellationToken GetDetachToken()
    {
        if (_detachCts is null || _detachCts.IsCancellationRequested)
        {
            _detachCts?.Dispose();
            _detachCts = new CancellationTokenSource();
        }
        return _detachCts.Token;
    }

    private void CancelDetachCts()
    {
        var previous = _detachCts;
        _detachCts = null;
        if (previous is not null)
        {
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { }
            previous.Dispose();
        }
    }

    private void ScheduleRebuild()
    {
        if (!IsStreaming)
        {
            FlushImmediateRebuild();
            return;
        }

        if (Environment.TickCount64 - _lastRebuildTickMs >= StreamingThrottleMs)
        {
            FlushImmediateRebuild();
            return;
        }

        _rebuildPending = true;
        if (_throttleTimer is null)
        {
            _throttleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(StreamingThrottleMs) };
            _throttleTimer.Tick += (_, _) =>
            {
                _throttleTimer.Stop();
                if (_rebuildPending)
                {
                    Rebuild();
                }
            };
        }

        if (!_throttleTimer.IsEnabled)
        {
            _throttleTimer.Start();
        }
    }

    private void FlushImmediateRebuild()
    {
        _throttleTimer?.Stop();
        _rebuildPending = false;
        Rebuild();
    }

    private void Rebuild()
    {
        _lastRebuildTickMs = Environment.TickCount64;
        _rebuildPending = false;

        var blocks = MarkdownParser.ParseBlocks(Source);
        if (blocks.Count == 0)
        {
            foreach (var old in _renderedBlocks)
            {
                if (old.CodeState is not null)
                {
                    old.CodeState.HighlightVersion++;
                }
            }
            _renderedBlocks.Clear();
            _root.Children.Clear();
            return;
        }

        var mono = Application.Current?.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default;
        var detachCt = GetDetachToken();

        // Update inkremental per blok agar blok sebelumnya tidak dihancurkan & posisi scroll tetap stabil
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            var isLastRootBlock = i == blocks.Count - 1;

            if (i < _renderedBlocks.Count)
            {
                var existing = _renderedBlocks[i];

                // Case A: blok tidak berubah sama sekali
                if (BlocksEqual(existing.Block, block))
                {
                    if (existing.CodeState is not null &&
                        existing.CodeEditor is not null &&
                        !existing.CodeState.HighlightCompleted &&
                        !existing.CodeState.HighlightInFlight)
                    {
                        TryHighlightCodeBlock(existing, block.Language, detachCt, isLastRootBlock);
                    }
                    continue;
                }

                // Case B: CodeBlock sedang bertambah baris secara in-place via AvaloniaEdit Document.Insert O(1)
                if (existing.Block.Kind == MdBlockKind.CodeBlock &&
                    block.Kind == MdBlockKind.CodeBlock &&
                    string.Equals(existing.Block.Language, block.Language, StringComparison.OrdinalIgnoreCase) &&
                    existing.CodeEditor is not null &&
                    existing.CodeState is not null)
                {
                    var wasHighlighted = existing.CodeState.HighlightCompleted;
                    existing.Block = block;
                    existing.CodeState.LatestCodeText = block.Text;
                    existing.CodeState.HighlightVersion++;
                    existing.CodeState.HighlightCompleted = false;
                    existing.CodeState.HighlightInFlight = false;

                    existing.CodeEditor.SetCode(block.Text, autoScrollToEnd: IsStreaming);

                    if (CodeSyntaxHighlighter.TryGetCachedHighlight(block.Text, block.Language, out var cached) &&
                        cached is { Count: > 0 })
                    {
                        existing.CodeEditor.SetHighlightedLines(cached);
                        existing.CodeState.HighlightCompleted = true;
                    }
                    else
                    {
                        if (wasHighlighted)
                        {
                            existing.CodeEditor.SetHighlightedLines(null);
                        }
                        TryHighlightCodeBlock(existing, block.Language, detachCt, isLastRootBlock);
                    }
                    continue;
                }

                // Case C: Paragraph atau Heading sedang bertambah teks secara in-place
                if (existing.Block.Kind == block.Kind &&
                    existing.Block.Level == block.Level &&
                    existing.InlineTextBlock is not null &&
                    block.Kind is MdBlockKind.Paragraph or MdBlockKind.Heading)
                {
                    existing.Block = block;
                    var inlines = block.Inlines.Count > 0 ? block.Inlines : MarkdownParser.ParseInlines(block.Text);
                    var baseSize = block.Kind == MdBlockKind.Heading
                        ? block.Level switch
                        {
                            1 => 17.0,
                            2 => 15.0,
                            3 => 13.5,
                            _ => 13.0
                        }
                        : 13.0;
                    var baseWeight = block.Kind == MdBlockKind.Heading ? FontWeight.SemiBold : FontWeight.Normal;
                    var baseColorHex = block.Kind == MdBlockKind.Heading ? "#f3f4f6" : "#e5e7eb";
                    PopulateInlines(existing.InlineTextBlock, inlines, mono, baseWeight, baseColorHex);
                    existing.InlineTextBlock.FontSize = baseSize;
                    existing.InlineTextBlock.LineHeight = baseSize * 1.55;
                    continue;
                }

                // Case D: struktur blok berubah pada indeks i
                if (existing.CodeState is not null)
                {
                    existing.CodeState.HighlightVersion++;
                }
                var replacement = CreateRootBlock(block, mono, isLastRootBlock, detachCt);
                _renderedBlocks[i] = replacement;
                _root.Children[i] = replacement.Visual;
            }
            else
            {
                var created = CreateRootBlock(block, mono, isLastRootBlock, detachCt);
                _renderedBlocks.Add(created);
                _root.Children.Add(created.Visual);
            }
        }

        while (_renderedBlocks.Count > blocks.Count)
        {
            var lastIdx = _renderedBlocks.Count - 1;
            var removed = _renderedBlocks[lastIdx];
            if (removed.CodeState is not null)
            {
                removed.CodeState.HighlightVersion++;
            }
            _renderedBlocks.RemoveAt(lastIdx);
            _root.Children.RemoveAt(lastIdx);
        }
    }

    private static IBrush BrushHex(string hex) => CodeSyntaxHighlighter.GetCachedBrush(hex, Brushes.LightGray);

    private RenderedRootBlock CreateRootBlock(MdBlock block, FontFamily mono, bool isLastRootBlock, CancellationToken detachCt)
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
                    _ => 13.0
                };
                var inlines = block.Inlines.Count > 0 ? block.Inlines : MarkdownParser.ParseInlines(block.Text);
                var headingControl = CreateInlineText(inlines, mono, headingSize, FontWeight.SemiBold, "#f3f4f6");
                headingControl.Margin = new Thickness(0, block.Level <= 2 ? 4 : 2, 0, 0);
                return new RenderedRootBlock
                {
                    Block = block,
                    Visual = headingControl,
                    InlineTextBlock = headingControl
                };
            }

            case MdBlockKind.Paragraph:
            {
                var inlines = block.Inlines.Count > 0 ? block.Inlines : MarkdownParser.ParseInlines(block.Text);
                var paraControl = CreateInlineText(inlines, mono, 13.0, FontWeight.Normal, "#e5e7eb");
                return new RenderedRootBlock
                {
                    Block = block,
                    Visual = paraControl,
                    InlineTextBlock = paraControl
                };
            }

            case MdBlockKind.Quote:
            {
                var quoteControl = CreateQuote(block, mono, 13.0, detachCt);
                return new RenderedRootBlock { Block = block, Visual = quoteControl };
            }

            case MdBlockKind.Rule:
            {
                var rule = new Border
                {
                    Height = 1,
                    Background = BrushHex("#24242a"),
                    Margin = new Thickness(0, 4)
                };
                return new RenderedRootBlock { Block = block, Visual = rule };
            }

            case MdBlockKind.BulletList:
            case MdBlockKind.OrderedList:
            {
                var list = CreateList(block, mono, 13.0, detachCt);
                return new RenderedRootBlock { Block = block, Visual = list };
            }

            case MdBlockKind.CodeBlock:
            {
                var (border, codeEditor, state) = CreateCodeBlock(block, mono);
                var entry = new RenderedRootBlock
                {
                    Block = block,
                    Visual = border,
                    CodeEditor = codeEditor,
                    CodeState = state
                };
                TryHighlightCodeBlock(entry, block.Language, detachCt, isLastRootBlock);
                return entry;
            }

            case MdBlockKind.Table:
            default:
            {
                var table = CreateTable(block, mono);
                return new RenderedRootBlock { Block = block, Visual = table };
            }
        }
    }

    private Border CreateQuote(MdBlock block, FontFamily mono, double baseSize, CancellationToken detachCt)
    {
        var quotePanel = new StackPanel { Spacing = 6 };
        if (block.QuoteChildren.Count > 0)
        {
            RenderBlocks(block.QuoteChildren, quotePanel, mono, Math.Max(11.5, baseSize - 0.5), detachCt);
        }
        else
        {
            quotePanel.Children.Add(CreateInlineText(MarkdownParser.ParseInlines(block.Text), mono, Math.Max(11.5, baseSize - 0.5), FontWeight.Normal, "#a1a1aa"));
        }

        return new Border
        {
            BorderBrush = BrushHex("#3f3f4d"),
            BorderThickness = new Thickness(3, 0, 0, 0),
            Background = BrushHex("#111115"),
            CornerRadius = new CornerRadius(0, 6, 6, 0),
            Padding = new Thickness(12, 8),
            Child = quotePanel
        };
    }

    private void RenderBlocks(
        IReadOnlyList<MdBlock> blocks,
        StackPanel target,
        FontFamily mono,
        double baseSize,
        CancellationToken detachCt)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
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
                    target.Children.Add(CreateQuote(block, mono, baseSize, detachCt));
                    break;

                case MdBlockKind.Rule:
                    target.Children.Add(new Border
                    {
                        Height = 1,
                        Background = BrushHex("#24242a"),
                        Margin = new Thickness(0, 4)
                    });
                    break;

                case MdBlockKind.BulletList:
                case MdBlockKind.OrderedList:
                    target.Children.Add(CreateList(block, mono, baseSize, detachCt));
                    break;

                case MdBlockKind.CodeBlock:
                {
                    var (border, codeEditor, state) = CreateCodeBlock(block, mono);
                    var entry = new RenderedRootBlock
                    {
                        Block = block,
                        Visual = border,
                        CodeEditor = codeEditor,
                        CodeState = state
                    };
                    TryHighlightCodeBlock(entry, block.Language, detachCt, isLastRootBlock: false);
                    target.Children.Add(border);
                    break;
                }

                case MdBlockKind.Table:
                    target.Children.Add(CreateTable(block, mono));
                    break;
            }
        }
    }

    private StackPanel CreateList(MdBlock block, FontFamily mono, double baseSize, CancellationToken detachCt)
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
                Foreground = BrushHex(markerColor),
                FontFamily = mono,
                FontSize = isOrdered ? Math.Max(11.5, baseSize - 0.5) : baseSize,
                FontWeight = item.IsTaskChecked == true ? FontWeight.Bold : FontWeight.Normal,
                Margin = new Thickness(0, 1, 0, 0)
            });

            var contentPanel = new StackPanel { Spacing = 5 };
            RenderBlocks(item.Children, contentPanel, mono, baseSize, detachCt);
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
            Foreground = BrushHex(baseColorHex),
            LineHeight = size * 1.55
        };

        PopulateInlines(tb, parts, mono, baseWeight, baseColorHex);
        return tb;
    }

    private static void PopulateInlines(
        SelectableTextBlock tb,
        IEnumerable<MdInline> parts,
        FontFamily mono,
        FontWeight baseWeight,
        string baseColorHex)
    {
        var baseColor = BrushHex(baseColorHex);
        var boldColor = BrushHex("#f3f4f6");
        var codeBg = BrushHex("#16161e");
        var codeFg = BrushHex("#93c5fd");
        var fileBg = BrushHex("#15151e");
        var fileFg = BrushHex("#7dd3fc");
        var linkFg = BrushHex("#60a5fa");

        tb.Foreground = baseColor;
        tb.FontWeight = baseWeight;
        var inlines = tb.Inlines ??= [];
        inlines.Clear();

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
    }

    private (Border Visual, CodeBlockEditorControl CodeEditor, CodeBlockState State) CreateCodeBlock(MdBlock block, FontFamily mono)
    {
        var state = new CodeBlockState { LatestCodeText = block.Text };
        var copyText = new TextBlock { Text = "Copy", FontFamily = mono, FontSize = 11, Foreground = BrushHex("#9a9aa6") };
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
                    new SvgIcon { IconName = "copy", Width = 12, Height = 12, Foreground = BrushHex("#9a9aa6") },
                    copyText
                }
            }
        };
        copyBtn.Click += async (_, _) =>
        {
            try
            {
                var top = TopLevel.GetTopLevel(this);
                if (top?.Clipboard is not null)
                {
                    await top.Clipboard.SetTextAsync(state.LatestCodeText);
                    copyText.Text = "Copied";
                    await Task.Delay(1400);
                    copyText.Text = "Copy";
                }
            }
            catch
            {
                // Abaikan error akses clipboard OS yang sedang dikunci aplikasi lain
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
            Foreground = BrushHex("#71717a"),
            VerticalAlignment = VerticalAlignment.Center
        });

        var codeEditor = new CodeBlockEditorControl(mono);
        codeEditor.SetCode(block.Text, autoScrollToEnd: IsStreaming);

        var border = new Border
        {
            Margin = new Thickness(0, 2, 0, 2),
            Background = BrushHex("#0d0d10"),
            BorderBrush = BrushHex("#24242a"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = new StackPanel
            {
                Children =
                {
                    header,
                    new Border { Height = 1, Background = BrushHex("#1f1f26") },
                    codeEditor
                }
            }
        };

        return (border, codeEditor, state);
    }

    private void TryHighlightCodeBlock(RenderedRootBlock entry, string language, CancellationToken detachCt, bool isLastRootBlock)
    {
        if (entry.CodeEditor is null || entry.CodeState is null) return;
        var codeText = entry.CodeState.LatestCodeText;

        if (CodeSyntaxHighlighter.TryGetCachedHighlight(codeText, language, out var cached) &&
            cached is { Count: > 0 })
        {
            entry.CodeEditor.SetHighlightedLines(cached);
            entry.CodeState.HighlightCompleted = true;
            entry.CodeState.HighlightInFlight = false;
            return;
        }

        var shouldHighlightAsync = !string.IsNullOrWhiteSpace(language) && (!IsStreaming || !isLastRootBlock);
        if (!shouldHighlightAsync || entry.CodeState.HighlightInFlight)
        {
            return;
        }

        var expectedVersion = entry.CodeState.HighlightVersion;
        entry.CodeState.HighlightInFlight = true;
        _ = HighlightCodeBlockAsync(entry, codeText, language, expectedVersion, detachCt);
    }

    private async Task HighlightCodeBlockAsync(
        RenderedRootBlock entry,
        string codeText,
        string language,
        int expectedHighlightVersion,
        CancellationToken ct)
    {
        try
        {
            var highlighted = await Task.Run(() => CodeSyntaxHighlighter.HighlightCode(codeText, language), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || highlighted is null || highlighted.Count == 0)
            {
                if (entry.CodeState is { } st && st.HighlightVersion == expectedHighlightVersion)
                {
                    st.HighlightInFlight = false;
                }
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (entry.CodeState is not { } st || st.HighlightVersion != expectedHighlightVersion)
                {
                    return;
                }

                st.HighlightInFlight = false;
                if (ct.IsCancellationRequested || entry.CodeEditor is null || VisualRoot is null)
                {
                    return;
                }

                entry.CodeEditor.SetHighlightedLines(highlighted);
                st.HighlightCompleted = true;
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException)
        {
            if (entry.CodeState is { } st && st.HighlightVersion == expectedHighlightVersion)
            {
                st.HighlightInFlight = false;
            }
        }
        catch
        {
            if (entry.CodeState is { } st && st.HighlightVersion == expectedHighlightVersion)
            {
                st.HighlightInFlight = false;
            }
        }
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

        var borderBrush = BrushHex("#24242a");
        var headerBg = BrushHex("#16161b");
        var rowBg = BrushHex("#0e0e11");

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
                    Background = isHeader ? headerBg : rowBg,
                    BorderBrush = borderBrush,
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
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = scroller
        };
    }

    private static bool BlocksEqual(MdBlock a, MdBlock b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Kind != b.Kind || a.Level != b.Level) return false;
        if (!string.Equals(a.Language, b.Language, StringComparison.Ordinal)) return false;
        if (!string.Equals(a.Text, b.Text, StringComparison.Ordinal)) return false;
        if (!InlinesEqual(a.Inlines, b.Inlines)) return false;
        if (!ListItemsEqual(a.ListItems, b.ListItems)) return false;
        if (!BlockListsEqual(a.QuoteChildren, b.QuoteChildren)) return false;
        if (!TableRowsEqual(a.TableRows, b.TableRows)) return false;
        if (!TableCellInlinesEqual(a.TableCellInlines, b.TableCellInlines)) return false;
        return true;
    }

    private static bool BlockListsEqual(List<MdBlock> a, List<MdBlock> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!BlocksEqual(a[i], b[i])) return false;
        }
        return true;
    }

    private static bool ListItemsEqual(List<MdListItem> a, List<MdListItem> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].IsTaskChecked != b[i].IsTaskChecked ||
                !string.Equals(a[i].Marker, b[i].Marker, StringComparison.Ordinal) ||
                !BlockListsEqual(a[i].Children, b[i].Children))
            {
                return false;
            }
        }
        return true;
    }

    private static bool InlinesEqual(List<MdInline> a, List<MdInline> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.Kind != y.Kind ||
                x.IsBold != y.IsBold ||
                x.IsItalic != y.IsItalic ||
                x.IsStrikethrough != y.IsStrikethrough ||
                x.IsCode != y.IsCode ||
                x.IsLink != y.IsLink ||
                x.IsFileRef != y.IsFileRef ||
                !string.Equals(x.Text, y.Text, StringComparison.Ordinal) ||
                !string.Equals(x.Target, y.Target, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TableRowsEqual(List<List<string>> a, List<List<string>> b)
    {
        if (a.Count != b.Count) return false;
        for (var r = 0; r < a.Count; r++)
        {
            if (a[r].Count != b[r].Count) return false;
            for (var c = 0; c < a[r].Count; c++)
            {
                if (!string.Equals(a[r][c], b[r][c], StringComparison.Ordinal)) return false;
            }
        }
        return true;
    }

    private static bool TableCellInlinesEqual(List<List<List<MdInline>>> a, List<List<List<MdInline>>> b)
    {
        if (a.Count != b.Count) return false;
        for (var r = 0; r < a.Count; r++)
        {
            if (a[r].Count != b[r].Count) return false;
            for (var c = 0; c < a[r].Count; c++)
            {
                if (!InlinesEqual(a[r][c], b[r][c])) return false;
            }
        }
        return true;
    }
}
