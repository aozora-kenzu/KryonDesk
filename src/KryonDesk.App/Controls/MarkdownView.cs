using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using KryonDesk.App.Services;
using KryonDesk.Core.Markdown;

namespace KryonDesk.App.Controls;

// Renderer Markdown native Avalonia berbasis AST Markdig dengan rekonsiliasi in-place rekursif (tanpa flicker/lompat saat streaming)
public sealed class MarkdownView : UserControl
{
    // Sedikit di bawah 16ms agar timer 15.6ms Windows pada streamPacerTimer tidak bentrok dengan throttle rebuild
    private const int StreamingThrottleMs = 12;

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
        public string Language { get; set; } = string.Empty;
        public int HighlightVersion { get; set; }
        public bool HighlightCompleted { get; set; }
        public bool HighlightInFlight { get; set; }
        public bool IsPreviewable { get; set; }
        public bool UserToggledView { get; set; }
        public bool IsPreviewMode { get; set; }
        public string LastRenderedSvg { get; set; } = string.Empty;
        public Action<bool>? ApplyPreviewMode { get; set; }
        public Action? RefreshDiagramPreview { get; set; }
    }

    private sealed class RenderedTableState
    {
        public int RowCount { get; init; }
        public int ColCount { get; init; }
        public List<List<SelectableTextBlock>> CellBlocks { get; init; } = [];
        public List<List<List<MdInline>>> CellInlines { get; init; } = [];
    }

    private sealed class RenderedListItemNode
    {
        public MdListItem Item { get; set; } = null!;
        public Grid RowVisual { get; init; } = null!;
        public TextBlock MarkerTextBlock { get; init; } = null!;
        public StackPanel ContentPanel { get; init; } = null!;
        public List<RenderedBlockNode> ChildNodes { get; } = [];
    }

    private sealed class RenderedBlockNode
    {
        public MdBlock Block { get; set; } = null!;
        public Control Visual { get; set; } = null!;
        public SelectableTextBlock? InlineTextBlock { get; set; }
        public List<MdInline>? LastInlines { get; set; }
        public CodeBlockEditorControl? CodeEditor { get; set; }
        public CodeBlockState? CodeState { get; set; }
        public StackPanel? ContainerPanel { get; set; }
        public List<RenderedListItemNode>? ListItems { get; set; }
        public List<RenderedBlockNode>? ChildNodes { get; set; }
        public RenderedTableState? TableState { get; set; }
    }

    private readonly record struct InlineLinkRange(int Start, int End, string Url);

    private sealed class InlineLinkState
    {
        public List<InlineLinkRange> Links { get; } = [];
        public string? PressedUrl { get; set; }
        public Point PressedPoint { get; set; }
        public string? HoverUrl { get; set; }
        public bool HandlersAttached { get; set; }
    }

    private static readonly ConditionalWeakTable<SelectableTextBlock, InlineLinkState> InlineLinkStates = new();
    private static readonly Cursor LinkHandCursor = new(StandardCursorType.Hand);

    private readonly StackPanel _root = new() { Spacing = 10 };
    private readonly List<RenderedBlockNode> _renderedBlocks = [];
    private DispatcherTimer? _throttleTimer;
    private long _lastRebuildTickMs;
    private bool _rebuildPending;
    private CancellationTokenSource? _detachCts;
    private FontFamily? _appliedFontFamily;
    private bool _fontSubscribed;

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
        if (!_fontSubscribed)
        {
            AppFontManager.FontChanged += OnAppFontChanged;
            _fontSubscribed = true;
        }

        if (_rebuildPending)
        {
            FlushImmediateRebuild();
            return;
        }

        var activeFont = AppFontManager.CurrentFontFamily;
        if (_renderedBlocks.Count > 0 && !Equals(_appliedFontFamily, activeFont))
        {
            _appliedFontFamily = activeFont;
            ApplyFontFamilyRecursive(_renderedBlocks, activeFont);
        }

        // Pulihkan syntax highlight untuk blok kode yang sempat dibatalkan saat kontrol di-detach
        var detachCt = GetDetachToken();
        RecoverCodeBlockHighlights(_renderedBlocks, detachCt, isRoot: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_fontSubscribed)
        {
            AppFontManager.FontChanged -= OnAppFontChanged;
            _fontSubscribed = false;
        }
        _throttleTimer?.Stop();
        _rebuildPending = false;
        CancelDetachCts();
        ResetHighlightInFlight(_renderedBlocks);
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAppFontChanged(FontFamily nextFont)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (VisualRoot is null || _renderedBlocks.Count == 0)
            {
                return;
            }
            _appliedFontFamily = nextFont;
            ApplyFontFamilyRecursive(_renderedBlocks, nextFont);
        });
    }

    private static void ApplyFontFamilyRecursive(List<RenderedBlockNode> nodes, FontFamily mono)
    {
        foreach (var entry in nodes)
        {
            if (entry.InlineTextBlock is not null)
            {
                ApplyFontToInlineTextBlock(entry.InlineTextBlock, mono);
            }

            if (entry.CodeEditor is not null)
            {
                entry.CodeEditor.SetFontFamily(mono);
                ApplyFontToVisualDescendants(entry.Visual, mono);
            }

            if (entry.TableState is not null)
            {
                foreach (var row in entry.TableState.CellBlocks)
                {
                    foreach (var cell in row)
                    {
                        ApplyFontToInlineTextBlock(cell, mono);
                    }
                }
            }

            if (entry.ChildNodes is not null)
            {
                ApplyFontFamilyRecursive(entry.ChildNodes, mono);
            }

            if (entry.ListItems is not null)
            {
                foreach (var li in entry.ListItems)
                {
                    li.MarkerTextBlock.FontFamily = mono;
                    ApplyFontFamilyRecursive(li.ChildNodes, mono);
                }
            }
        }
    }

    private static void ApplyFontToInlineTextBlock(SelectableTextBlock tb, FontFamily mono)
    {
        tb.FontFamily = mono;
        if (tb.Inlines is null) return;
        foreach (var inline in tb.Inlines)
        {
            if (inline is Run run)
            {
                run.FontFamily = mono;
            }
        }
    }

    private static void ApplyFontToVisualDescendants(Control root, FontFamily mono)
    {
        if (root is TextBlock tb)
        {
            tb.FontFamily = mono;
        }
        else if (root is Border border && border.Child is Control child)
        {
            ApplyFontToVisualDescendants(child, mono);
        }
        else if (root is Panel panel)
        {
            foreach (var c in panel.Children)
            {
                if (c is Control ctrl && ctrl is not CodeBlockEditorControl)
                {
                    ApplyFontToVisualDescendants(ctrl, mono);
                }
            }
        }
        else if (root is ContentControl cc && cc.Content is Control contentCtrl && cc is not CodeBlockEditorControl)
        {
            ApplyFontToVisualDescendants(contentCtrl, mono);
        }
    }

    private void RecoverCodeBlockHighlights(List<RenderedBlockNode> nodes, CancellationToken detachCt, bool isRoot)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var entry = nodes[i];
            if (entry.CodeEditor is not null && entry.CodeState is not null && !entry.CodeState.HighlightCompleted)
            {
                entry.CodeState.HighlightInFlight = false;
                var isLastRootBlock = isRoot && i == nodes.Count - 1;
                TryHighlightCodeBlock(entry, entry.Block.Language, detachCt, isLastRootBlock);
            }
            if (entry.ChildNodes is not null)
            {
                RecoverCodeBlockHighlights(entry.ChildNodes, detachCt, isRoot: false);
            }
            if (entry.ListItems is not null)
            {
                foreach (var li in entry.ListItems)
                {
                    RecoverCodeBlockHighlights(li.ChildNodes, detachCt, isRoot: false);
                }
            }
        }
    }

    private static void ResetHighlightInFlight(List<RenderedBlockNode> nodes)
    {
        foreach (var entry in nodes)
        {
            if (entry.CodeState is not null)
            {
                entry.CodeState.HighlightInFlight = false;
            }
            if (entry.ChildNodes is not null)
            {
                ResetHighlightInFlight(entry.ChildNodes);
            }
            if (entry.ListItems is not null)
            {
                foreach (var li in entry.ListItems)
                {
                    ResetHighlightInFlight(li.ChildNodes);
                }
            }
        }
    }

    private static void InvalidateCodeHighlightsRecursive(RenderedBlockNode node)
    {
        if (node.CodeState is not null)
        {
            node.CodeState.HighlightVersion++;
        }
        if (node.ChildNodes is not null)
        {
            foreach (var c in node.ChildNodes) InvalidateCodeHighlightsRecursive(c);
        }
        if (node.ListItems is not null)
        {
            foreach (var li in node.ListItems)
            {
                foreach (var c in li.ChildNodes) InvalidateCodeHighlightsRecursive(c);
            }
        }
    }

    private static void EnsureOpaqueRecursive(List<RenderedBlockNode> nodes)
    {
        foreach (var entry in nodes)
        {
            if (entry.Visual.Opacity < 0.999)
            {
                entry.Visual.Opacity = 1.0;
            }
            if (entry.ChildNodes is not null)
            {
                EnsureOpaqueRecursive(entry.ChildNodes);
            }
            if (entry.ListItems is not null)
            {
                foreach (var li in entry.ListItems)
                {
                    if (li.RowVisual.Opacity < 0.999)
                    {
                        li.RowVisual.Opacity = 1.0;
                    }
                    EnsureOpaqueRecursive(li.ChildNodes);
                }
            }
        }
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
            _throttleTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(StreamingThrottleMs),
                DispatcherPriority.Render,
                (_, _) =>
                {
                    _throttleTimer?.Stop();
                    if (_rebuildPending)
                    {
                        Rebuild();
                    }
                });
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
        if (!IsStreaming)
        {
            EnsureOpaqueRecursive(_renderedBlocks);
        }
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
                InvalidateCodeHighlightsRecursive(old);
            }
            _renderedBlocks.Clear();
            _root.Children.Clear();
            return;
        }

        var mono = AppFontManager.CurrentFontFamily;
        _appliedFontFamily = mono;
        var detachCt = GetDetachToken();
        var allowFade = IsStreaming && VisualRoot is not null;

        ReconcileBlockList(blocks, _root, _renderedBlocks, mono, baseSize: 13.0, detachCt, isRoot: true, allowFade: allowFade);
    }

    // Rekonsiliasi rekursif in-place untuk root, list bersarang, dan blockquote sehingga blok sebelumnya tidak pernah dihancurkan saat streaming
    private void ReconcileBlockList(
        IReadOnlyList<MdBlock> blocks,
        StackPanel targetPanel,
        List<RenderedBlockNode> renderedNodes,
        FontFamily mono,
        double baseSize,
        CancellationToken detachCt,
        bool isRoot,
        bool allowFade)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            var isLastRootBlock = isRoot && i == blocks.Count - 1;

            if (i < renderedNodes.Count)
            {
                var existing = renderedNodes[i];

                // Case A: blok tidak berubah sama sekali
                if (BlocksEqual(existing.Block, block))
                {
                    if (existing.CodeState is not null)
                    {
                        if (existing.CodeState.IsPreviewable && !IsStreaming && !existing.CodeState.UserToggledView && !existing.CodeState.IsPreviewMode)
                        {
                            existing.CodeState.RefreshDiagramPreview?.Invoke();
                            existing.CodeState.ApplyPreviewMode?.Invoke(true);
                        }
                        if (existing.CodeEditor is not null &&
                            !existing.CodeState.HighlightCompleted &&
                            !existing.CodeState.HighlightInFlight)
                        {
                            TryHighlightCodeBlock(existing, block.Language, detachCt, isLastRootBlock);
                        }
                    }
                    continue;
                }

                // Case B: CodeBlock bertambah teks secara in-place via AvaloniaEdit Document.Insert O(1)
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
                    if (existing.CodeState.IsPreviewable)
                    {
                        if (!IsStreaming && !existing.CodeState.UserToggledView)
                        {
                            existing.CodeState.RefreshDiagramPreview?.Invoke();
                            existing.CodeState.ApplyPreviewMode?.Invoke(true);
                        }
                        else if (existing.CodeState.IsPreviewMode)
                        {
                            existing.CodeState.RefreshDiagramPreview?.Invoke();
                        }
                    }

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

                // Case C: Paragraph atau Heading diperbarui in-place (hanya mengubah Run terakhir yang tumbuh)
                if (existing.Block.Kind == block.Kind &&
                    existing.Block.Level == block.Level &&
                    existing.InlineTextBlock is not null &&
                    block.Kind is MdBlockKind.Paragraph or MdBlockKind.Heading)
                {
                    existing.Block = block;
                    var inlines = block.Inlines.Count > 0 ? block.Inlines : MarkdownParser.ParseInlines(block.Text);
                    var resolvedSize = ResolveBlockFontSize(block, baseSize);
                    var baseWeight = block.Kind == MdBlockKind.Heading ? FontWeight.SemiBold : FontWeight.Normal;
                    var baseColorHex = block.Kind == MdBlockKind.Heading ? "#f3f4f6" : "#e5e7eb";
                    UpdateInlinesInPlace(existing.InlineTextBlock, existing.LastInlines, inlines, mono, baseWeight, baseColorHex);
                    existing.LastInlines = [.. inlines];
                    existing.InlineTextBlock.FontSize = resolvedSize;
                    existing.InlineTextBlock.LineHeight = resolvedSize * 1.55;
                    continue;
                }

                // Case D: BulletList / OrderedList diperbarui in-place per item tanpa menghancurkan item sebelumnya
                if (existing.Block.Kind == block.Kind &&
                    block.Kind is MdBlockKind.BulletList or MdBlockKind.OrderedList &&
                    existing.ContainerPanel is not null &&
                    existing.ListItems is not null)
                {
                    existing.Block = block;
                    ReconcileListInPlace(existing, block, mono, baseSize, detachCt, allowFade);
                    continue;
                }

                // Case E: Quote diperbarui in-place secara rekursif
                if (existing.Block.Kind == MdBlockKind.Quote &&
                    block.Kind == MdBlockKind.Quote &&
                    existing.ContainerPanel is not null &&
                    existing.ChildNodes is not null)
                {
                    existing.Block = block;
                    var quoteChildren = GetNormalizedQuoteChildren(block);
                    ReconcileBlockList(
                        quoteChildren,
                        existing.ContainerPanel,
                        existing.ChildNodes,
                        mono,
                        Math.Max(11.5, baseSize - 0.5),
                        detachCt,
                        isRoot: false,
                        allowFade: allowFade);
                    continue;
                }

                // Case F: Table dengan jumlah baris & kolom sama diperbarui in-place per sel
                if (existing.Block.Kind == MdBlockKind.Table &&
                    block.Kind == MdBlockKind.Table &&
                    existing.TableState is { } ts &&
                    block.TableRows.Count == ts.RowCount &&
                    (block.TableRows.Count == 0 ? 0 : block.TableRows.Max(r => r.Count)) == ts.ColCount)
                {
                    existing.Block = block;
                    UpdateTableInPlace(ts, block, mono);
                    continue;
                }

                // Fallback: jenis blok benar-benar berubah (mis. paragraf berubah menjadi heading/codeblock)
                InvalidateCodeHighlightsRecursive(existing);
                var replacement = CreateBlockNode(block, mono, baseSize, isLastRootBlock, detachCt);
                renderedNodes[i] = replacement;
                targetPanel.Children[i] = replacement.Visual;
            }
            else
            {
                var created = CreateBlockNode(block, mono, baseSize, isLastRootBlock, detachCt);
                if (allowFade)
                {
                    ApplyStreamingFadeIn(created.Visual);
                }
                renderedNodes.Add(created);
                targetPanel.Children.Add(created.Visual);
            }
        }

        while (renderedNodes.Count > blocks.Count)
        {
            var lastIdx = renderedNodes.Count - 1;
            var removed = renderedNodes[lastIdx];
            InvalidateCodeHighlightsRecursive(removed);
            renderedNodes.RemoveAt(lastIdx);
            targetPanel.Children.RemoveAt(lastIdx);
        }
    }

    private void ReconcileListInPlace(
        RenderedBlockNode listNode,
        MdBlock block,
        FontFamily mono,
        double baseSize,
        CancellationToken detachCt,
        bool allowFade)
    {
        var listPanel = listNode.ContainerPanel!;
        var renderedItems = listNode.ListItems!;
        var isOrdered = block.Kind == MdBlockKind.OrderedList;

        for (var i = 0; i < block.ListItems.Count; i++)
        {
            var item = block.ListItems[i];
            if (i < renderedItems.Count)
            {
                var existingItem = renderedItems[i];
                if (ListItemEqual(existingItem.Item, item))
                {
                    continue;
                }

                existingItem.Item = item;
                UpdateListMarker(existingItem.MarkerTextBlock, existingItem.RowVisual, item, isOrdered, baseSize);
                ReconcileBlockList(
                    item.Children,
                    existingItem.ContentPanel,
                    existingItem.ChildNodes,
                    mono,
                    baseSize,
                    detachCt,
                    isRoot: false,
                    allowFade: allowFade);
            }
            else
            {
                var createdItem = CreateListItemNode(item, isOrdered, mono, baseSize, detachCt);
                if (allowFade)
                {
                    ApplyStreamingFadeIn(createdItem.RowVisual);
                }
                renderedItems.Add(createdItem);
                listPanel.Children.Add(createdItem.RowVisual);
            }
        }

        while (renderedItems.Count > block.ListItems.Count)
        {
            var lastIdx = renderedItems.Count - 1;
            var removed = renderedItems[lastIdx];
            foreach (var c in removed.ChildNodes) InvalidateCodeHighlightsRecursive(c);
            renderedItems.RemoveAt(lastIdx);
            listPanel.Children.RemoveAt(lastIdx);
        }
    }

    private static void ApplyStreamingFadeIn(Control visual)
    {
        visual.Opacity = 0.2;
        visual.Transitions =
        [
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(140),
                Easing = new CubicEaseOut()
            }
        ];
        Dispatcher.UIThread.Post(() => visual.Opacity = 1.0, DispatcherPriority.Render);
    }

    private static double ResolveBlockFontSize(MdBlock block, double baseSize)
    {
        if (block.Kind != MdBlockKind.Heading) return baseSize;
        return block.Level switch
        {
            1 => 17.0,
            2 => 15.0,
            3 => 13.5,
            _ => baseSize
        };
    }

    private static List<MdBlock> GetNormalizedQuoteChildren(MdBlock block)
    {
        if (block.QuoteChildren.Count > 0)
        {
            return block.QuoteChildren;
        }
        return
        [
            new MdBlock
            {
                Kind = MdBlockKind.Paragraph,
                Text = block.Text,
                Inlines = MarkdownParser.ParseInlines(block.Text)
            }
        ];
    }

    private static IBrush BrushHex(string hex) => CodeSyntaxHighlighter.GetCachedBrush(hex, Brushes.LightGray);

    private RenderedBlockNode CreateBlockNode(MdBlock block, FontFamily mono, double baseSize, bool isLastRootBlock, CancellationToken detachCt)
    {
        switch (block.Kind)
        {
            case MdBlockKind.Heading:
            {
                var headingSize = ResolveBlockFontSize(block, baseSize);
                var inlines = block.Inlines.Count > 0 ? block.Inlines : MarkdownParser.ParseInlines(block.Text);
                var headingControl = CreateInlineText(inlines, mono, headingSize, FontWeight.SemiBold, "#f3f4f6");
                headingControl.Margin = new Thickness(0, block.Level <= 2 ? 4 : 2, 0, 0);
                return new RenderedBlockNode
                {
                    Block = block,
                    Visual = headingControl,
                    InlineTextBlock = headingControl,
                    LastInlines = [.. inlines]
                };
            }

            case MdBlockKind.Paragraph:
            {
                var inlines = block.Inlines.Count > 0 ? block.Inlines : MarkdownParser.ParseInlines(block.Text);
                var paraControl = CreateInlineText(inlines, mono, baseSize, FontWeight.Normal, "#e5e7eb");
                return new RenderedBlockNode
                {
                    Block = block,
                    Visual = paraControl,
                    InlineTextBlock = paraControl,
                    LastInlines = [.. inlines]
                };
            }

            case MdBlockKind.Quote:
            {
                var quotePanel = new StackPanel { Spacing = 6 };
                var childNodes = new List<RenderedBlockNode>();
                var quoteChildren = GetNormalizedQuoteChildren(block);
                var quoteSize = Math.Max(11.5, baseSize - 0.5);
                foreach (var child in quoteChildren)
                {
                    var node = CreateBlockNode(child, mono, quoteSize, isLastRootBlock: false, detachCt);
                    childNodes.Add(node);
                    quotePanel.Children.Add(node.Visual);
                }

                var border = new Border
                {
                    BorderBrush = BrushHex("#3f3f4d"),
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Background = BrushHex("#111115"),
                    CornerRadius = new CornerRadius(0, 6, 6, 0),
                    Padding = new Thickness(12, 8),
                    Child = quotePanel
                };
                return new RenderedBlockNode
                {
                    Block = block,
                    Visual = border,
                    ContainerPanel = quotePanel,
                    ChildNodes = childNodes
                };
            }

            case MdBlockKind.Rule:
            {
                var rule = new Border
                {
                    Height = 1,
                    Background = BrushHex("#24242a"),
                    Margin = new Thickness(0, 4)
                };
                return new RenderedBlockNode { Block = block, Visual = rule };
            }

            case MdBlockKind.BulletList:
            case MdBlockKind.OrderedList:
            {
                var listPanel = new StackPanel { Spacing = 5, Margin = new Thickness(6, 0, 0, 0) };
                var isOrdered = block.Kind == MdBlockKind.OrderedList;
                var items = new List<RenderedListItemNode>(block.ListItems.Count);
                foreach (var item in block.ListItems)
                {
                    var itemNode = CreateListItemNode(item, isOrdered, mono, baseSize, detachCt);
                    items.Add(itemNode);
                    listPanel.Children.Add(itemNode.RowVisual);
                }
                return new RenderedBlockNode
                {
                    Block = block,
                    Visual = listPanel,
                    ContainerPanel = listPanel,
                    ListItems = items
                };
            }

            case MdBlockKind.CodeBlock:
            {
                var (border, codeEditor, state) = CreateCodeBlock(block, mono);
                var entry = new RenderedBlockNode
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
                var (tableVisual, tableState) = CreateTable(block, mono);
                return new RenderedBlockNode
                {
                    Block = block,
                    Visual = tableVisual,
                    TableState = tableState
                };
            }
        }
    }

    private RenderedListItemNode CreateListItemNode(
        MdListItem item,
        bool isOrdered,
        FontFamily mono,
        double baseSize,
        CancellationToken detachCt)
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

        var markerTb = new TextBlock
        {
            FontFamily = mono,
            Margin = new Thickness(0, 1, 0, 0)
        };
        UpdateListMarker(markerTb, row, item, isOrdered, baseSize);
        row.Children.Add(markerTb);

        var contentPanel = new StackPanel { Spacing = 5 };
        Grid.SetColumn(contentPanel, 1);
        row.Children.Add(contentPanel);

        var node = new RenderedListItemNode
        {
            Item = item,
            RowVisual = row,
            MarkerTextBlock = markerTb,
            ContentPanel = contentPanel
        };

        foreach (var child in item.Children)
        {
            var childNode = CreateBlockNode(child, mono, baseSize, isLastRootBlock: false, detachCt);
            node.ChildNodes.Add(childNode);
            contentPanel.Children.Add(childNode.Visual);
        }

        return node;
    }

    private static void UpdateListMarker(TextBlock markerTb, Grid row, MdListItem item, bool isOrdered, double baseSize)
    {
        var markerWidth = isOrdered ? Math.Max(24, item.Marker.Length * 8 + 8) : 18;
        if (row.ColumnDefinitions.Count > 0)
        {
            row.ColumnDefinitions[0].Width = new GridLength(markerWidth, GridUnitType.Pixel);
        }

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

        markerTb.Text = markerText;
        markerTb.Foreground = BrushHex(markerColor);
        markerTb.FontSize = isOrdered ? Math.Max(11.5, baseSize - 0.5) : baseSize;
        markerTb.FontWeight = item.IsTaskChecked == true ? FontWeight.Bold : FontWeight.Normal;
    }

    private static SelectableTextBlock CreateInlineText(
        IReadOnlyList<MdInline> parts,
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

        UpdateInlinesInPlace(tb, previousParts: null, parts, mono, baseWeight, baseColorHex);
        return tb;
    }

    private static void UpdateInlinesInPlace(
        SelectableTextBlock tb,
        IReadOnlyList<MdInline>? previousParts,
        IReadOnlyList<MdInline> nextParts,
        FontFamily mono,
        FontWeight baseWeight,
        string baseColorHex)
    {
        var baseColor = BrushHex(baseColorHex);
        tb.Foreground = baseColor;
        tb.FontWeight = baseWeight;
        var inlines = tb.Inlines ??= [];

        // Jalur cepat saat streaming: bila seluruh inline sebelumnya identik dan hanya teks Run terakhir yang bertambah, ubah properti Text in-place
        if (previousParts is not null &&
            previousParts.Count == nextParts.Count &&
            inlines.Count == nextParts.Count &&
            nextParts.Count > 0)
        {
            var lastIdx = nextParts.Count - 1;
            var prefixMatches = true;
            for (var i = 0; i < lastIdx; i++)
            {
                if (!InlineEqual(previousParts[i], nextParts[i]))
                {
                    prefixMatches = false;
                    break;
                }
            }

            if (prefixMatches &&
                InlineStyleEqual(previousParts[lastIdx], nextParts[lastIdx]) &&
                nextParts[lastIdx].Kind == MdInlineKind.Text &&
                inlines[lastIdx] is Run lastRun)
            {
                var formatted = FormatInlineText(nextParts[lastIdx]);
                if (!string.Equals(lastRun.Text, formatted, StringComparison.Ordinal))
                {
                    lastRun.Text = formatted;
                }
                return;
            }
        }

        // Jalur inkremental umum: pertahankan prefiks inline yang tidak berubah, hanya perbarui bagian ekornya
        var commonPrefix = 0;
        if (previousParts is not null && inlines.Count == previousParts.Count)
        {
            var limit = Math.Min(previousParts.Count, nextParts.Count);
            while (commonPrefix < limit && InlineEqual(previousParts[commonPrefix], nextParts[commonPrefix]))
            {
                commonPrefix++;
            }
        }

        if (commonPrefix == 0)
        {
            inlines.Clear();
        }
        else
        {
            while (inlines.Count > commonPrefix)
            {
                inlines.RemoveAt(inlines.Count - 1);
            }
        }

        var boldColor = BrushHex("#f3f4f6");
        var codeBg = BrushHex("#16161e");
        var codeFg = BrushHex("#93c5fd");
        var fileBg = BrushHex("#15151e");
        var fileFg = BrushHex("#7dd3fc");
        var linkFg = BrushHex("#60a5fa");

        for (var i = commonPrefix; i < nextParts.Count; i++)
        {
            var part = nextParts[i];
            if (part.Kind == MdInlineKind.LineBreak)
            {
                inlines.Add(new LineBreak());
                continue;
            }

            var run = new Run(FormatInlineText(part))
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

        SyncInlineLinkTargets(tb, nextParts);
    }

    private static void SyncInlineLinkTargets(SelectableTextBlock tb, IReadOnlyList<MdInline> parts)
    {
        var hasAnyLink = false;
        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i].IsLink && !string.IsNullOrWhiteSpace(parts[i].Target))
            {
                hasAnyLink = true;
                break;
            }
        }

        if (!hasAnyLink)
        {
            if (InlineLinkStates.TryGetValue(tb, out var existing))
            {
                existing.Links.Clear();
                existing.PressedUrl = null;
                if (existing.HoverUrl is not null)
                {
                    existing.HoverUrl = null;
                    tb.ClearValue(CursorProperty);
                    ToolTip.SetTip(tb, null);
                }
            }
            return;
        }

        var state = InlineLinkStates.GetOrCreateValue(tb);
        state.Links.Clear();

        var offset = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part.Kind == MdInlineKind.LineBreak)
            {
                offset += 1;
                continue;
            }

            var len = FormatInlineText(part).Length;
            if (part.IsLink && len > 0 && MarkdownParser.TryNormalizeExternalUrl(part.Target, out var safeUri) && safeUri is not null)
            {
                state.Links.Add(new InlineLinkRange(offset, offset + len, safeUri.AbsoluteUri));
            }
            offset += len;
        }

        if (state.Links.Count > 0 && !state.HandlersAttached)
        {
            state.HandlersAttached = true;
            tb.AddHandler(InputElement.PointerMovedEvent, (_, e) => OnInlinePointerMoved(tb, state, e), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
            tb.AddHandler(InputElement.PointerExitedEvent, (_, _) => OnInlinePointerExited(tb, state), RoutingStrategies.Bubble, handledEventsToo: true);
            tb.AddHandler(InputElement.PointerPressedEvent, (_, e) => OnInlinePointerPressed(tb, state, e), RoutingStrategies.Tunnel, handledEventsToo: true);
            tb.AddHandler(InputElement.PointerReleasedEvent, (_, e) => OnInlinePointerReleased(tb, state, e), RoutingStrategies.Bubble, handledEventsToo: true);
        }
    }

    private static bool TryGetLinkAtPoint(SelectableTextBlock tb, InlineLinkState state, Point point, out string url)
    {
        url = string.Empty;
        if (state.Links.Count == 0)
        {
            return false;
        }

        var layout = tb.TextLayout;
        if (layout is null)
        {
            return false;
        }

        var pad = tb.Padding;
        var textPoint = new Point(point.X - pad.Left, point.Y - pad.Top);
        if (textPoint.X < 0 || textPoint.Y < 0)
        {
            return false;
        }

        var hit = layout.HitTestPoint(textPoint);
        if (!hit.IsInside)
        {
            return false;
        }

        var charIndex = hit.CharacterHit.FirstCharacterIndex;
        foreach (var link in state.Links)
        {
            if (charIndex >= link.Start && charIndex < link.End)
            {
                url = link.Url;
                return true;
            }
        }

        return false;
    }

    private static void OnInlinePointerMoved(SelectableTextBlock tb, InlineLinkState state, PointerEventArgs e)
    {
        if (TryGetLinkAtPoint(tb, state, e.GetPosition(tb), out var url))
        {
            if (!string.Equals(state.HoverUrl, url, StringComparison.Ordinal))
            {
                state.HoverUrl = url;
                tb.Cursor = LinkHandCursor;
                ToolTip.SetTip(tb, url);
            }
        }
        else if (state.HoverUrl is not null)
        {
            state.HoverUrl = null;
            tb.ClearValue(CursorProperty);
            ToolTip.SetTip(tb, null);
        }
    }

    private static void OnInlinePointerExited(SelectableTextBlock tb, InlineLinkState state)
    {
        if (state.HoverUrl is not null)
        {
            state.HoverUrl = null;
            tb.ClearValue(CursorProperty);
            ToolTip.SetTip(tb, null);
        }
    }

    private static void OnInlinePointerPressed(SelectableTextBlock tb, InlineLinkState state, PointerPressedEventArgs e)
    {
        state.PressedUrl = null;
        if (e.ClickCount != 1)
        {
            return;
        }

        var pt = e.GetCurrentPoint(tb);
        if (!pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (TryGetLinkAtPoint(tb, state, pt.Position, out var url))
        {
            state.PressedUrl = url;
            state.PressedPoint = pt.Position;
        }
    }

    private static void OnInlinePointerReleased(SelectableTextBlock tb, InlineLinkState state, PointerReleasedEventArgs e)
    {
        var pressedUrl = state.PressedUrl;
        var pressedPoint = state.PressedPoint;
        state.PressedUrl = null;

        if (string.IsNullOrWhiteSpace(pressedUrl) || e.InitialPressMouseButton != MouseButton.Left)
        {
            return;
        }

        var releasePoint = e.GetPosition(tb);
        if (Math.Abs(releasePoint.X - pressedPoint.X) > 6.0 || Math.Abs(releasePoint.Y - pressedPoint.Y) > 6.0)
        {
            return;
        }

        if (!string.IsNullOrEmpty(tb.SelectedText))
        {
            return;
        }

        if (TryGetLinkAtPoint(tb, state, releasePoint, out var releasedUrl))
        {
            OpenExternalUrl(releasedUrl);
        }
    }

    private static void OpenExternalUrl(string rawUrl)
    {
        if (!MarkdownParser.TryNormalizeExternalUrl(rawUrl, out var safeUri) || safeUri is null)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(safeUri.AbsoluteUri)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // Abaikan error saat membuka browser default sistem
        }
    }

    private static string FormatInlineText(MdInline part)
        => part.IsCode || part.IsFileRef ? $"\u2009{part.Text}\u2009" : part.Text;

    private (Border Visual, CodeBlockEditorControl CodeEditor, CodeBlockState State) CreateCodeBlock(MdBlock block, FontFamily mono)
    {
        var isPreviewable = DiagramSvgRenderer.IsPreviewableLanguage(block.Language, block.Text);
        var state = new CodeBlockState
        {
            LatestCodeText = block.Text,
            Language = block.Language ?? string.Empty,
            IsPreviewable = isPreviewable
        };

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

        var rightActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6
        };

        var codeEditor = new CodeBlockEditorControl(mono);
        codeEditor.SetCode(block.Text, autoScrollToEnd: IsStreaming);

        Control bodyControl = codeEditor;

        if (isPreviewable)
        {
            var diagramControl = new SvgDiagramPreviewControl
            {
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var previewErrorText = new TextBlock
            {
                FontFamily = mono,
                FontSize = 11,
                Foreground = BrushHex("#f87171"),
                TextWrapping = TextWrapping.Wrap,
                IsVisible = false,
                Margin = new Thickness(12, 10)
            };
            var previewContainer = new Border
            {
                Background = BrushHex("#09090d"),
                Padding = new Thickness(10),
                IsVisible = false,
                Child = new StackPanel
                {
                    Children = { diagramControl, previewErrorText }
                }
            };

            var toggleText = new TextBlock { Text = "Preview", FontFamily = mono, FontSize = 11, Foreground = BrushHex("#60a5fa") };
            var toggleIcon = new SvgIcon { IconName = "eye", Width = 12, Height = 12, Foreground = BrushHex("#60a5fa") };
            var toggleBtn = new Button
            {
                Padding = new Thickness(8, 3),
                CornerRadius = new CornerRadius(6),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children = { toggleIcon, toggleText }
                }
            };

            var copySvgText = new TextBlock { Text = "SVG", FontFamily = mono, FontSize = 11, Foreground = BrushHex("#9a9aa6") };
            var copySvgBtn = new Button
            {
                Padding = new Thickness(8, 3),
                CornerRadius = new CornerRadius(6),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new SvgIcon { IconName = "code", Width = 12, Height = 12, Foreground = BrushHex("#9a9aa6") },
                        copySvgText
                    }
                }
            };

            void RefreshPreview()
            {
                if (DiagramSvgRenderer.TryRenderToSvg(state.Language, state.LatestCodeText, out var svg, out var err))
                {
                    state.LastRenderedSvg = svg;
                    diagramControl.SvgMarkup = svg;
                    diagramControl.IsVisible = true;
                    previewErrorText.IsVisible = false;
                }
                else
                {
                    state.LastRenderedSvg = string.Empty;
                    diagramControl.IsVisible = false;
                    previewErrorText.Text = err ?? "Unable to render diagram preview.";
                    previewErrorText.IsVisible = true;
                }
            }

            void SetPreviewMode(bool showPreview)
            {
                state.IsPreviewMode = showPreview;
                if (showPreview)
                {
                    RefreshPreview();
                }
                previewContainer.IsVisible = showPreview;
                codeEditor.IsVisible = !showPreview;
                toggleText.Text = showPreview ? "Code" : "Preview";
                toggleIcon.IconName = showPreview ? "code" : "eye";
            }

            state.RefreshDiagramPreview = RefreshPreview;
            state.ApplyPreviewMode = SetPreviewMode;

            toggleBtn.Click += (_, _) =>
            {
                state.UserToggledView = true;
                SetPreviewMode(!state.IsPreviewMode);
            };

            copySvgBtn.Click += async (_, _) =>
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(state.LastRenderedSvg))
                    {
                        RefreshPreview();
                    }
                    var top = TopLevel.GetTopLevel(this);
                    if (top?.Clipboard is not null && !string.IsNullOrWhiteSpace(state.LastRenderedSvg))
                    {
                        await top.Clipboard.SetTextAsync(state.LastRenderedSvg);
                        copySvgText.Text = "Copied";
                        await Task.Delay(1400);
                        copySvgText.Text = "SVG";
                    }
                }
                catch { }
            };

            rightActions.Children.Add(toggleBtn);
            rightActions.Children.Add(copySvgBtn);

            bodyControl = new Grid
            {
                Children = { codeEditor, previewContainer }
            };

            // Jika tidak sedang streaming, tampilkan pratinjau diagram/SVG langsung
            if (!IsStreaming)
            {
                SetPreviewMode(true);
            }
        }

        rightActions.Children.Add(copyBtn);

        var header = new DockPanel
        {
            Margin = new Thickness(12, 6, 8, 6),
            Children = { rightActions }
        };
        DockPanel.SetDock(rightActions, Dock.Right);
        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(block.Language) ? "code" : block.Language,
            FontFamily = mono,
            FontSize = 11,
            Foreground = BrushHex("#71717a"),
            VerticalAlignment = VerticalAlignment.Center
        });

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
                    bodyControl
                }
            }
        };

        return (border, codeEditor, state);
    }

    private void TryHighlightCodeBlock(RenderedBlockNode entry, string language, CancellationToken detachCt, bool isLastRootBlock)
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
        RenderedBlockNode entry,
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

    private static (Border Visual, RenderedTableState State) CreateTable(MdBlock block, FontFamily mono)
    {
        if (block.TableRows.Count == 0)
        {
            return (new Border(), new RenderedTableState { RowCount = 0, ColCount = 0 });
        }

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
        var state = new RenderedTableState { RowCount = block.TableRows.Count, ColCount = cols };

        for (var r = 0; r < block.TableRows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var isHeader = r == 0;
            var rowBlocks = new List<SelectableTextBlock>(cols);
            var rowInlines = new List<List<MdInline>>(cols);

            for (var c = 0; c < cols; c++)
            {
                var hasPreparsed = r < block.TableCellInlines.Count && c < block.TableCellInlines[r].Count;
                var cellInlines = hasPreparsed
                    ? block.TableCellInlines[r][c]
                    : MarkdownParser.ParseInlines(c < block.TableRows[r].Count ? block.TableRows[r][c] : string.Empty);

                var tb = CreateInlineText(cellInlines, mono, 12, isHeader ? FontWeight.SemiBold : FontWeight.Normal, isHeader ? "#f3f4f6" : "#d4d4d8");
                rowBlocks.Add(tb);
                rowInlines.Add([.. cellInlines]);

                var cell = new Border
                {
                    Background = isHeader ? headerBg : rowBg,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(0, 0, c < cols - 1 ? 1 : 0, r < block.TableRows.Count - 1 ? 1 : 0),
                    Padding = new Thickness(10, 6),
                    Child = tb
                };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }

            state.CellBlocks.Add(rowBlocks);
            state.CellInlines.Add(rowInlines);
        }

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            AllowAutoHide = false,
            Content = grid
        };

        var border = new Border
        {
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = scroller
        };

        return (border, state);
    }

    private static void UpdateTableInPlace(RenderedTableState state, MdBlock block, FontFamily mono)
    {
        for (var r = 0; r < state.RowCount; r++)
        {
            var isHeader = r == 0;
            for (var c = 0; c < state.ColCount; c++)
            {
                var hasPreparsed = r < block.TableCellInlines.Count && c < block.TableCellInlines[r].Count;
                var nextInlines = hasPreparsed
                    ? block.TableCellInlines[r][c]
                    : MarkdownParser.ParseInlines(c < block.TableRows[r].Count ? block.TableRows[r][c] : string.Empty);

                var prevInlines = state.CellInlines[r][c];
                if (InlinesEqual(prevInlines, nextInlines)) continue;

                UpdateInlinesInPlace(
                    state.CellBlocks[r][c],
                    prevInlines,
                    nextInlines,
                    mono,
                    isHeader ? FontWeight.SemiBold : FontWeight.Normal,
                    isHeader ? "#f3f4f6" : "#d4d4d8");
                state.CellInlines[r][c] = [.. nextInlines];
            }
        }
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

    private static bool ListItemEqual(MdListItem a, MdListItem b)
        => a.IsTaskChecked == b.IsTaskChecked &&
           string.Equals(a.Marker, b.Marker, StringComparison.Ordinal) &&
           BlockListsEqual(a.Children, b.Children);

    private static bool ListItemsEqual(List<MdListItem> a, List<MdListItem> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!ListItemEqual(a[i], b[i])) return false;
        }
        return true;
    }

    private static bool InlineStyleEqual(MdInline x, MdInline y)
        => x.Kind == y.Kind &&
           x.IsBold == y.IsBold &&
           x.IsItalic == y.IsItalic &&
           x.IsStrikethrough == y.IsStrikethrough &&
           x.IsCode == y.IsCode &&
           x.IsLink == y.IsLink &&
           x.IsFileRef == y.IsFileRef &&
           string.Equals(x.Target, y.Target, StringComparison.Ordinal);

    private static bool InlineEqual(MdInline x, MdInline y)
        => InlineStyleEqual(x, y) && string.Equals(x.Text, y.Text, StringComparison.Ordinal);

    private static bool InlinesEqual(List<MdInline> a, List<MdInline> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!InlineEqual(a[i], b[i])) return false;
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
