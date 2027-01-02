using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using KryonDesk.App.Controls.Markdown;
using KryonDesk.App.Services;
using KryonDesk.App.ViewModels;
using KryonDesk.Core.Markdown;
using KryonDesk.Core.Models;

namespace KryonDesk.App.Controls;

// Orchestrator renderer Markdown native Avalonia berbasis AST Markdig dengan rekonsiliasi in-place rekursif.
// Tanggung jawab rendering inline, tabel responsif, dan code block/diagram dipisah ke folder Controls/Markdown/.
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

    private readonly StackPanel _root = new() { Spacing = 10 };
    private readonly List<RenderedBlockNode> _renderedBlocks = [];
    private DispatcherTimer? _throttleTimer;
    private long _lastRebuildTickMs;
    private bool _rebuildPending;
    private CancellationTokenSource? _detachCts;
    private FontFamily? _appliedFontFamily;
    private double _appliedChatFontSize = AppFontCatalog.DefaultChatFontSize;
    private string _appliedAppearanceSignature = AppChatAppearanceManager.CurrentSignature;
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
            AppFontManager.ChatFontSizeChanged += OnAppChatFontSizeChanged;
            AppChatAppearanceManager.AppearanceChanged += OnChatAppearanceChanged;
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

        var activeSize = AppFontManager.CurrentChatFontSize;
        if (_renderedBlocks.Count > 0 && Math.Abs(_appliedChatFontSize - activeSize) > 0.01)
        {
            _appliedChatFontSize = activeSize;
            ApplyChatFontSizeRecursive(_renderedBlocks, activeSize);
        }

        var activeAppearanceSig = AppChatAppearanceManager.CurrentSignature;
        if (_renderedBlocks.Count > 0 && !string.Equals(_appliedAppearanceSignature, activeAppearanceSig, StringComparison.Ordinal))
        {
            _appliedAppearanceSignature = activeAppearanceSig;
            ApplyChatAppearanceRecursive(_renderedBlocks);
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
            AppFontManager.ChatFontSizeChanged -= OnAppChatFontSizeChanged;
            AppChatAppearanceManager.AppearanceChanged -= OnChatAppearanceChanged;
            _fontSubscribed = false;
        }
        _throttleTimer?.Stop();
        CancelDetachCts();
        ResetHighlightInFlight(_renderedBlocks);
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAppFontChanged(FontFamily nextFont)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (VisualRoot is null || _renderedBlocks.Count == 0) return;
            _appliedFontFamily = nextFont;
            ApplyFontFamilyRecursive(_renderedBlocks, nextFont);
        });
    }

    private void OnAppChatFontSizeChanged(double nextSize)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (VisualRoot is null || _renderedBlocks.Count == 0) return;
            _appliedChatFontSize = nextSize;
            ApplyChatFontSizeRecursive(_renderedBlocks, nextSize);
        });
    }

    private void OnChatAppearanceChanged(ChatAppearanceSettings _)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (VisualRoot is null || _renderedBlocks.Count == 0) return;
            _appliedAppearanceSignature = AppChatAppearanceManager.CurrentSignature;
            ApplyChatAppearanceRecursive(_renderedBlocks);
        });
    }

    private static void ApplyChatAppearanceRecursive(List<RenderedBlockNode> nodes)
    {
        var appearance = AppChatAppearanceManager.Current;
        foreach (var entry in nodes)
        {
            if (entry.InlineTextBlock is not null)
            {
                var isHeading = entry.Block.Kind == MdBlockKind.Heading;
                var weight = isHeading ? FontWeight.SemiBold : FontWeight.Normal;
                var colorHex = isHeading ? appearance.BoldTextColor : appearance.AssistantTextColor;
                MarkdownInlineEngine.ApplyAppearance(entry.InlineTextBlock, entry.LastInlines, weight, colorHex);
            }

            if (entry.CodeEditor is not null)
            {
                entry.CodeEditor.SetBackgroundBrush(AppChatAppearanceManager.CodeBlockBgBrush);
                if (entry.Visual is Border codeBorder)
                {
                    codeBorder.Background = AppChatAppearanceManager.CodeBlockBgBrush;
                }
            }

            if (entry.TableState is not null)
            {
                for (var r = 0; r < entry.TableState.CellBlocks.Count; r++)
                {
                    var isHeader = r == 0;
                    var row = entry.TableState.CellBlocks[r];
                    for (var c = 0; c < row.Count; c++)
                    {
                        IReadOnlyList<MdInline>? cellInlines =
                            r < entry.TableState.CellInlines.Count && c < entry.TableState.CellInlines[r].Count
                                ? entry.TableState.CellInlines[r][c]
                                : null;
                        MarkdownInlineEngine.ApplyAppearance(
                            row[c],
                            cellInlines,
                            isHeader ? FontWeight.SemiBold : FontWeight.Normal,
                            isHeader ? appearance.BoldTextColor : appearance.AssistantTextColor);
                    }
                }
            }

            if (entry.ChildNodes is not null)
            {
                ApplyChatAppearanceRecursive(entry.ChildNodes);
            }

            if (entry.ListItems is not null)
            {
                foreach (var li in entry.ListItems)
                {
                    ApplyChatAppearanceRecursive(li.ChildNodes);
                }
            }
        }
    }

    private static void ApplyChatFontSizeRecursive(List<RenderedBlockNode> nodes, double baseSize)
    {
        foreach (var entry in nodes)
        {
            if (entry.InlineTextBlock is not null)
            {
                var resolved = ResolveBlockFontSize(entry.Block, baseSize);
                MarkdownInlineEngine.ApplyFontSize(entry.InlineTextBlock, resolved, entry.LastInlines);
            }

            if (entry.CodeEditor is not null)
            {
                entry.CodeEditor.SetFontSize(Math.Max(10.0, baseSize - 1.0));
            }

            if (entry.TableState is not null)
            {
                var cellSize = Math.Max(10.5, baseSize - 0.5);
                for (var r = 0; r < entry.TableState.CellBlocks.Count; r++)
                {
                    var row = entry.TableState.CellBlocks[r];
                    for (var c = 0; c < row.Count; c++)
                    {
                        IReadOnlyList<MdInline>? cellInlines =
                            r < entry.TableState.CellInlines.Count && c < entry.TableState.CellInlines[r].Count
                                ? entry.TableState.CellInlines[r][c]
                                : null;
                        MarkdownInlineEngine.ApplyFontSize(row[c], cellSize, cellInlines);
                    }
                }
            }

            if (entry.ChildNodes is not null)
            {
                ApplyChatFontSizeRecursive(entry.ChildNodes, baseSize);
            }

            if (entry.ListItems is not null)
            {
                foreach (var li in entry.ListItems)
                {
                    var markerText = li.MarkerTextBlock.Text;
                    var isOrdered = !string.IsNullOrEmpty(markerText) && char.IsDigit(markerText[0]);
                    li.MarkerTextBlock.FontSize = isOrdered ? Math.Max(10.5, baseSize - 0.5) : baseSize;
                    ApplyChatFontSizeRecursive(li.ChildNodes, baseSize);
                }
            }
        }
    }

    private static void ApplyFontFamilyRecursive(List<RenderedBlockNode> nodes, FontFamily mono)
    {
        foreach (var entry in nodes)
        {
            if (entry.InlineTextBlock is not null)
            {
                MarkdownInlineEngine.ApplyFontFamily(entry.InlineTextBlock, mono);
            }

            if (entry.CodeEditor is not null)
            {
                entry.CodeEditor.SetFontFamily(mono);
                MarkdownInlineEngine.ApplyFontToVisualDescendants(entry.Visual, mono);
            }

            if (entry.TableState is not null)
            {
                foreach (var row in entry.TableState.CellBlocks)
                {
                    foreach (var cell in row)
                    {
                        MarkdownInlineEngine.ApplyFontFamily(cell, mono);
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

    private void RecoverCodeBlockHighlights(List<RenderedBlockNode> nodes, CancellationToken detachCt, bool isRoot)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var entry = nodes[i];
            if (entry.CodeEditor is not null && entry.CodeState is not null && !entry.CodeState.HighlightCompleted)
            {
                entry.CodeState.HighlightInFlight = false;
                var isLastRootBlock = isRoot && i == nodes.Count - 1;
                MarkdownCodeBlockRenderer.TryHighlightCodeBlock(
                    this, entry.CodeEditor, entry.CodeState, entry.Block.Language, detachCt, IsStreaming, isLastRootBlock);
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
            if (entry.CodeState is not null) entry.CodeState.HighlightInFlight = false;
            if (entry.ChildNodes is not null) ResetHighlightInFlight(entry.ChildNodes);
            if (entry.ListItems is not null)
            {
                foreach (var li in entry.ListItems) ResetHighlightInFlight(li.ChildNodes);
            }
        }
    }

    private static void InvalidateCodeHighlightsRecursive(RenderedBlockNode node)
    {
        if (node.CodeState is not null) node.CodeState.HighlightVersion++;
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
            if (entry.Visual.Opacity < 0.999) entry.Visual.Opacity = 1.0;
            if (entry.ChildNodes is not null) EnsureOpaqueRecursive(entry.ChildNodes);
            if (entry.ListItems is not null)
            {
                foreach (var li in entry.ListItems)
                {
                    if (li.RowVisual.Opacity < 0.999) li.RowVisual.Opacity = 1.0;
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
        if (VisualRoot is null)
        {
            _throttleTimer?.Stop();
            _rebuildPending = true;
            return;
        }

        if (!IsStreaming || Environment.TickCount64 - _lastRebuildTickMs >= StreamingThrottleMs)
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
                    if (VisualRoot is null) return;
                    if (_rebuildPending) Rebuild();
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
            foreach (var old in _renderedBlocks) InvalidateCodeHighlightsRecursive(old);
            _renderedBlocks.Clear();
            _root.Children.Clear();
            return;
        }

        var mono = AppFontManager.CurrentFontFamily;
        var baseSize = AppFontManager.CurrentChatFontSize;
        _appliedFontFamily = mono;
        _appliedChatFontSize = baseSize;
        _appliedAppearanceSignature = AppChatAppearanceManager.CurrentSignature;
        var detachCt = GetDetachToken();
        var reducedMotion = TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel vm && vm.ReducedMotion;
        var allowFade = IsStreaming && VisualRoot is not null && AppAnimationPolicy.ShouldAnimate(reducedMotion);

        ReconcileBlockList(blocks, _root, _renderedBlocks, mono, baseSize, detachCt, isRoot: true, allowFade: allowFade);
    }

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

                if (MarkdownBlockEquality.BlocksEqual(existing.Block, block))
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
                            MarkdownCodeBlockRenderer.TryHighlightCodeBlock(
                                this, existing.CodeEditor, existing.CodeState, block.Language, detachCt, IsStreaming, isLastRootBlock);
                        }
                    }
                    continue;
                }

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
                        if (wasHighlighted) existing.CodeEditor.SetHighlightedLines(null);
                        MarkdownCodeBlockRenderer.TryHighlightCodeBlock(
                            this, existing.CodeEditor, existing.CodeState, block.Language, detachCt, IsStreaming, isLastRootBlock);
                    }
                    continue;
                }

                if (existing.Block.Kind == block.Kind &&
                    existing.Block.Level == block.Level &&
                    existing.InlineTextBlock is not null &&
                    block.Kind is MdBlockKind.Paragraph or MdBlockKind.Heading)
                {
                    existing.Block = block;
                    var inlines = block.Inlines.Count > 0 ? block.Inlines : MarkdownParser.ParseInlines(block.Text);
                    var resolvedSize = ResolveBlockFontSize(block, baseSize);
                    var baseWeight = block.Kind == MdBlockKind.Heading ? FontWeight.SemiBold : FontWeight.Normal;
                    var baseColorHex = block.Kind == MdBlockKind.Heading
                        ? AppChatAppearanceManager.Current.BoldTextColor
                        : AppChatAppearanceManager.Current.AssistantTextColor;
                    MarkdownInlineEngine.UpdateInlinesInPlace(existing.InlineTextBlock, existing.LastInlines, inlines, mono, resolvedSize, baseWeight, baseColorHex);
                    existing.LastInlines = [.. inlines];
                    existing.InlineTextBlock.FontSize = resolvedSize;
                    existing.InlineTextBlock.LineHeight = resolvedSize * 1.65;
                    continue;
                }

                if (existing.Block.Kind == block.Kind &&
                    block.Kind is MdBlockKind.BulletList or MdBlockKind.OrderedList &&
                    existing.ContainerPanel is not null &&
                    existing.ListItems is not null)
                {
                    existing.Block = block;
                    ReconcileListInPlace(existing, block, mono, baseSize, detachCt, allowFade);
                    continue;
                }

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

                if (existing.Block.Kind == MdBlockKind.Table &&
                    block.Kind == MdBlockKind.Table &&
                    existing.TableState is { } ts &&
                    block.TableRows.Count == ts.RowCount &&
                    (block.TableRows.Count == 0 ? 0 : block.TableRows.Max(r => r.Count)) == ts.ColCount)
                {
                    existing.Block = block;
                    MarkdownTableRenderer.UpdateTableInPlace(ts, block, mono, baseSize);
                    continue;
                }

                InvalidateCodeHighlightsRecursive(existing);
                var replacement = CreateBlockNode(block, mono, baseSize, isLastRootBlock, detachCt);
                renderedNodes[i] = replacement;
                targetPanel.Children[i] = replacement.Visual;
            }
            else
            {
                var created = CreateBlockNode(block, mono, baseSize, isLastRootBlock, detachCt);
                if (allowFade) ApplyStreamingFadeIn(created.Visual);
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
                if (MarkdownBlockEquality.ListItemEqual(existingItem.Item, item)) continue;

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
                if (allowFade) ApplyStreamingFadeIn(createdItem.RowVisual);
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
            1 => baseSize + 4.0,
            2 => baseSize + 2.0,
            3 => baseSize + 0.5,
            _ => baseSize
        };
    }

    private static List<MdBlock> GetNormalizedQuoteChildren(MdBlock block)
    {
        if (block.QuoteChildren.Count > 0) return block.QuoteChildren;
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

    private RenderedBlockNode CreateBlockNode(MdBlock block, FontFamily mono, double baseSize, bool isLastRootBlock, CancellationToken detachCt)
    {
        switch (block.Kind)
        {
            case MdBlockKind.Heading:
            {
                var headingSize = ResolveBlockFontSize(block, baseSize);
                var inlines = block.Inlines.Count > 0 ? block.Inlines : MarkdownParser.ParseInlines(block.Text);
                var headingControl = MarkdownInlineEngine.CreateInlineText(inlines, mono, headingSize, FontWeight.SemiBold, AppChatAppearanceManager.Current.BoldTextColor);
                var headingVisual = MarkdownInlineEngine.WrapWithPillBackdrop(headingControl);
                headingVisual.Margin = new Thickness(0, block.Level <= 2 ? 4 : 2, 0, 0);
                return new RenderedBlockNode
                {
                    Block = block,
                    Visual = headingVisual,
                    InlineTextBlock = headingControl,
                    LastInlines = [.. inlines]
                };
            }

            case MdBlockKind.Paragraph:
            {
                var inlines = block.Inlines.Count > 0 ? block.Inlines : MarkdownParser.ParseInlines(block.Text);
                var paraControl = MarkdownInlineEngine.CreateInlineText(inlines, mono, baseSize, FontWeight.Normal, AppChatAppearanceManager.Current.AssistantTextColor);
                return new RenderedBlockNode
                {
                    Block = block,
                    Visual = MarkdownInlineEngine.WrapWithPillBackdrop(paraControl),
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
                    BorderBrush = MarkdownInlineEngine.BrushHex("#3f3f4d"),
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Background = MarkdownInlineEngine.BrushHex("#111115"),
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
                    Background = MarkdownInlineEngine.BrushHex("#24242a"),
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
                var (border, codeEditor, state) = MarkdownCodeBlockRenderer.CreateCodeBlock(this, block, mono, baseSize, IsStreaming);
                var entry = new RenderedBlockNode
                {
                    Block = block,
                    Visual = border,
                    CodeEditor = codeEditor,
                    CodeState = state
                };
                MarkdownCodeBlockRenderer.TryHighlightCodeBlock(
                    this, codeEditor, state, block.Language, detachCt, IsStreaming, isLastRootBlock);
                return entry;
            }

            case MdBlockKind.Table:
            default:
            {
                var (tableVisual, tableState) = MarkdownTableRenderer.CreateTable(block, mono, baseSize);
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
        markerTb.Foreground = MarkdownInlineEngine.BrushHex(markerColor);
        markerTb.FontSize = isOrdered ? Math.Max(11.5, baseSize - 0.5) : baseSize;
        markerTb.FontWeight = item.IsTaskChecked == true ? FontWeight.Bold : FontWeight.Normal;
    }
}
