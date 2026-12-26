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
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using KryonDesk.App.Services;
using KryonDesk.App.ViewModels;
using KryonDesk.Core.Markdown;
using KryonDesk.Core.Models;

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

    private readonly record struct InlineLinkRange(int Start, int End, string Tooltip, string? ExternalUrl, ParsedFileLink? LocalFile);

    private sealed class InlineLinkState
    {
        public List<InlineLinkRange> Links { get; } = [];
        public InlineLinkRange? PressedLink { get; set; }
        public Point PressedPoint { get; set; }
        public InlineLinkRange? HoverLink { get; set; }
        public bool HandlersAttached { get; set; }
    }

    // Subclass SelectableTextBlock yang menyimpan range pill inline code & hover file link.
    // Karena TextBlock.Render bersifat sealed di Avalonia 12, gambar pill dilukis pada layer
    // InlinePillBackdrop (IsHitTestVisible = false) tepat di belakang teks murni Run.
    private sealed class MarkdownTextBlock : SelectableTextBlock
    {
        protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

        public List<(int Start, int Length)> CodePillRanges { get; } = [];
        public (int Start, int Length)? HoveredLinkRange { get; set; }
        public Control? Backdrop { get; set; }

        public void InvalidateBackdrop() => Backdrop?.InvalidateVisual();

        protected override Size ArrangeOverride(Size finalSize)
        {
            var arranged = base.ArrangeOverride(finalSize);
            Backdrop?.InvalidateVisual();
            return arranged;
        }
    }

    private sealed class InlinePillBackdrop(MarkdownTextBlock target) : Control
    {
        private static readonly IBrush CodePillBgBrush = new ImmutableSolidColorBrush(Color.Parse("#181820"));
        private static readonly IPen CodePillBorderPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#2a2a36")), 1);
        private static readonly IBrush HoverLinkBgBrush = new ImmutableSolidColorBrush(Color.Parse("#182032"));

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var layout = target.TextLayout;
            if (layout is null || (target.CodePillRanges.Count == 0 && !target.HoveredLinkRange.HasValue))
            {
                return;
            }

            var padX = target.Padding.Left;
            var padY = target.Padding.Top;

            for (var i = 0; i < target.CodePillRanges.Count; i++)
            {
                var (start, length) = target.CodePillRanges[i];
                if (length <= 0) continue;
                try
                {
                    foreach (var r in layout.HitTestTextRange(start, length))
                    {
                        // Lewati kotak sempit akibat whitespace ekor agar tidak muncul potongan pill "|" di ujung baris
                        if (r.Width < 3.0 || r.Height <= 0) continue;
                        var pillRect = new Rect(
                            r.X + padX - 3.5,
                            r.Y + padY + 1.0,
                            r.Width + 7.0,
                            Math.Max(4.0, r.Height - 2.0));
                        context.DrawRectangle(CodePillBgBrush, CodePillBorderPen, pillRect, 4.5, 4.5);
                    }
                }
                catch
                {
                    // Abaikan range sementara yang belum sinkron saat streaming
                }
            }

            if (target.HoveredLinkRange is var (hStart, hLen) && hLen > 0)
            {
                try
                {
                    foreach (var r in layout.HitTestTextRange(hStart, hLen))
                    {
                        if (r.Width <= 0 || r.Height <= 0) continue;
                        var hoverRect = new Rect(
                            r.X + padX - 2.0,
                            r.Y + padY + 1.0,
                            r.Width + 4.0,
                            Math.Max(4.0, r.Height - 2.0));
                        context.DrawRectangle(HoverLinkBgBrush, null, hoverRect, 4.0, 4.0);
                    }
                }
                catch
                {
                    // Abaikan range sementara yang belum sinkron saat streaming
                }
            }
        }
    }

    private static Control WrapWithPillBackdrop(SelectableTextBlock tb)
    {
        if (tb is not MarkdownTextBlock mdTb)
        {
            return tb;
        }

        var backdrop = new InlinePillBackdrop(mdTb)
        {
            IsHitTestVisible = false
        };
        mdTb.Backdrop = backdrop;
        return new Grid
        {
            Children = { backdrop, mdTb }
        };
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
    private double _appliedChatFontSize = AppFontCatalog.DefaultChatFontSize;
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
            _fontSubscribed = false;
        }
        _throttleTimer?.Stop();
        // Pertahankan _rebuildPending bila ada pembaruan tertunda saat kontrol di-detach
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

    private void OnAppChatFontSizeChanged(double nextSize)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (VisualRoot is null || _renderedBlocks.Count == 0)
            {
                return;
            }
            _appliedChatFontSize = nextSize;
            ApplyChatFontSizeRecursive(_renderedBlocks, nextSize);
        });
    }

    private static void ApplyChatFontSizeRecursive(List<RenderedBlockNode> nodes, double baseSize)
    {
        foreach (var entry in nodes)
        {
            if (entry.InlineTextBlock is not null)
            {
                var resolved = ResolveBlockFontSize(entry.Block, baseSize);
                ApplyFontSizeToInlineTextBlock(entry.InlineTextBlock, resolved, entry.LastInlines);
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
                        ApplyFontSizeToInlineTextBlock(row[c], cellSize, cellInlines);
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

    private static void ApplyFontSizeToInlineTextBlock(
        SelectableTextBlock tb,
        double fontSize,
        IReadOnlyList<MdInline>? parts)
    {
        tb.FontSize = fontSize;
        tb.LineHeight = fontSize * 1.65;

        if (tb.Inlines is not null && parts is not null)
        {
            var inlineIdx = 0;
            foreach (var part in parts)
            {
                if (inlineIdx >= tb.Inlines.Count) break;
                if (part.Kind == MdInlineKind.LineBreak)
                {
                    inlineIdx++;
                    continue;
                }

                if (part.IsFileRef)
                {
                    if (tb.Inlines[inlineIdx] is Run glyphRun)
                    {
                        glyphRun.FontSize = Math.Max(10.0, fontSize - 1.0);
                    }
                    if (inlineIdx + 1 < tb.Inlines.Count && tb.Inlines[inlineIdx + 1] is Run nameRun)
                    {
                        nameRun.FontSize = fontSize;
                    }
                    inlineIdx += 2;
                    continue;
                }

                if (tb.Inlines[inlineIdx] is Run run)
                {
                    run.FontSize = part.IsCode ? Math.Max(10.0, fontSize - 0.5) : fontSize;
                }
                inlineIdx++;
            }
        }

        if (tb is MarkdownTextBlock mdTb)
        {
            mdTb.InvalidateBackdrop();
            Dispatcher.UIThread.Post(mdTb.InvalidateBackdrop, DispatcherPriority.Render);
        }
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
            else if (inline is InlineUIContainer container && container.Child is Control child)
            {
                ApplyFontToVisualDescendants(child, mono);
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
        // Tunda rebuild & jangan nyalakan timer saat kontrol belum terpasang di visual tree
        if (VisualRoot is null)
        {
            _throttleTimer?.Stop();
            _rebuildPending = true;
            return;
        }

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
                    if (VisualRoot is null)
                    {
                        return;
                    }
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
        var baseSize = AppFontManager.CurrentChatFontSize;
        _appliedFontFamily = mono;
        _appliedChatFontSize = baseSize;
        var detachCt = GetDetachToken();
        var reducedMotion = TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel vm && vm.ReducedMotion;
        var allowFade = IsStreaming && VisualRoot is not null && AppAnimationPolicy.ShouldAnimate(reducedMotion);

        ReconcileBlockList(blocks, _root, _renderedBlocks, mono, baseSize, detachCt, isRoot: true, allowFade: allowFade);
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
                    UpdateInlinesInPlace(existing.InlineTextBlock, existing.LastInlines, inlines, mono, resolvedSize, baseWeight, baseColorHex);
                    existing.LastInlines = [.. inlines];
                    existing.InlineTextBlock.FontSize = resolvedSize;
                    existing.InlineTextBlock.LineHeight = resolvedSize * 1.65;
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
            1 => baseSize + 4.0,
            2 => baseSize + 2.0,
            3 => baseSize + 0.5,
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
                var headingVisual = WrapWithPillBackdrop(headingControl);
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
                var paraControl = CreateInlineText(inlines, mono, baseSize, FontWeight.Normal, "#e5e7eb");
                return new RenderedBlockNode
                {
                    Block = block,
                    Visual = WrapWithPillBackdrop(paraControl),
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
                var (border, codeEditor, state) = CreateCodeBlock(block, mono, baseSize);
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
        var tb = new MarkdownTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontFamily = mono,
            FontSize = size,
            FontWeight = baseWeight,
            Foreground = BrushHex(baseColorHex),
            LineHeight = size * 1.65
        };

        UpdateInlinesInPlace(tb, previousParts: null, parts, mono, size, baseWeight, baseColorHex);
        return tb;
    }

    private static int InlineRunCount(MdInline part)
        => part.IsFileRef ? 2 : 1;

    private static int CountRenderedInlines(IReadOnlyList<MdInline> parts)
    {
        var count = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            count += InlineRunCount(parts[i]);
        }
        return count;
    }

    private static void UpdateInlinesInPlace(
        SelectableTextBlock tb,
        IReadOnlyList<MdInline>? previousParts,
        IReadOnlyList<MdInline> nextParts,
        FontFamily mono,
        double fontSize,
        FontWeight baseWeight,
        string baseColorHex)
    {
        var baseColor = BrushHex(baseColorHex);
        tb.Foreground = baseColor;
        tb.FontWeight = baseWeight;
        var inlines = tb.Inlines ??= [];

        var previousInlineCount = previousParts is not null ? CountRenderedInlines(previousParts) : -1;

        // Jalur cepat saat streaming: bila seluruh inline sebelumnya identik dan hanya teks Run terakhir yang bertambah, ubah properti Text in-place
        if (previousParts is not null &&
            previousParts.Count == nextParts.Count &&
            inlines.Count == previousInlineCount &&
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
                !nextParts[lastIdx].IsFileRef &&
                !nextParts[lastIdx].IsCode &&
                inlines[^1] is Run lastRun)
            {
                var formatted = FormatInlineText(nextParts[lastIdx]);
                if (!string.Equals(lastRun.Text, formatted, StringComparison.Ordinal))
                {
                    lastRun.Text = formatted;
                }
                SyncInlineLinkTargets(tb, nextParts);
                return;
            }
        }

        // Jalur inkremental umum: pertahankan prefiks inline yang tidak berubah, hanya perbarui bagian ekornya
        var commonPrefix = 0;
        var commonRunCount = 0;
        if (previousParts is not null && inlines.Count == previousInlineCount)
        {
            var limit = Math.Min(previousParts.Count, nextParts.Count);
            while (commonPrefix < limit && InlineEqual(previousParts[commonPrefix], nextParts[commonPrefix]))
            {
                commonRunCount += InlineRunCount(previousParts[commonPrefix]);
                commonPrefix++;
            }
        }

        if (commonRunCount == 0)
        {
            inlines.Clear();
        }
        else
        {
            while (inlines.Count > commonRunCount)
            {
                inlines.RemoveAt(inlines.Count - 1);
            }
        }

        var boldColor = BrushHex("#f3f4f6");
        var codeFg = BrushHex("#93c5fd");
        var fileLocalFg = BrushHex("#60a5fa");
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

            if (part.IsFileRef)
            {
                var hasLocalTarget = MarkdownParser.TryParseLocalFileLink(part.Target, out var localFile);
                var badge = FileTypeBadgeHelper.Resolve(hasLocalTarget ? localFile.LocalPath : part.Text);

                var glyphRun = new Run($"{badge.Glyph} ")
                {
                    FontFamily = mono,
                    FontSize = Math.Max(10.5, fontSize - 1.0),
                    FontWeight = FontWeight.Bold,
                    Foreground = BrushHex(badge.ColorHex)
                };

                var nameRun = new Run(part.Text)
                {
                    FontFamily = mono,
                    FontWeight = part.IsBold ? FontWeight.Bold : FontWeight.Medium,
                    FontStyle = part.IsItalic ? FontStyle.Italic : FontStyle.Normal,
                    Foreground = hasLocalTarget ? fileLocalFg : fileFg
                };

                if (part.IsStrikethrough)
                {
                    nameRun.TextDecorations = TextDecorations.Strikethrough;
                }

                inlines.Add(glyphRun);
                inlines.Add(nameRun);
                continue;
            }

            if (part.IsCode)
            {
                var codeRun = new Run(FormatInlineText(part))
                {
                    FontFamily = mono,
                    FontSize = Math.Max(11.0, fontSize - 0.5),
                    FontWeight = part.IsBold ? FontWeight.Bold : baseWeight,
                    FontStyle = part.IsItalic ? FontStyle.Italic : FontStyle.Normal,
                    Foreground = codeFg
                };

                if (part.IsStrikethrough && part.IsLink)
                {
                    codeRun.TextDecorations = [.. TextDecorations.Strikethrough, .. TextDecorations.Underline];
                }
                else if (part.IsStrikethrough)
                {
                    codeRun.TextDecorations = TextDecorations.Strikethrough;
                }
                else if (part.IsLink)
                {
                    codeRun.TextDecorations = TextDecorations.Underline;
                }

                inlines.Add(codeRun);
                continue;
            }

            var run = new Run(FormatInlineText(part))
            {
                FontFamily = mono,
                FontWeight = part.IsBold ? FontWeight.Bold : baseWeight,
                FontStyle = part.IsItalic ? FontStyle.Italic : FontStyle.Normal,
                Foreground = part.IsLink ? linkFg
                    : part.IsBold ? boldColor
                    : baseColor
            };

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

    private static string FormatLocalFileTooltip(ParsedFileLink fileLink)
    {
        if (fileLink.StartLine is { } start)
        {
            return fileLink.EndLine is { } end && end > start
                ? $"{fileLink.LocalPath} (lines {start}-{end})"
                : $"{fileLink.LocalPath} (line {start})";
        }
        return fileLink.LocalPath;
    }

    private static int _lineBreakTextLength;

    private static int GetLineBreakTextLength()
    {
        if (_lineBreakTextLength > 0)
        {
            return _lineBreakTextLength;
        }

        // LineBreak di Avalonia menyisipkan Environment.NewLine ("\r\n" = 2 char di Windows)
        var probe = new InlineCollection { new LineBreak() };
        _lineBreakTextLength = probe.Text is { Length: > 0 } txt ? txt.Length : Environment.NewLine.Length;
        return _lineBreakTextLength;
    }

    private static void SyncInlineLinkTargets(SelectableTextBlock tb, IReadOnlyList<MdInline> parts)
    {
        var mdTb = tb as MarkdownTextBlock;
        var prevPillCount = mdTb?.CodePillRanges.Count ?? 0;
        mdTb?.CodePillRanges.Clear();

        var newLinks = new List<InlineLinkRange>();
        var offset = 0;

        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part.Kind == MdInlineKind.LineBreak)
            {
                offset += GetLineBreakTextLength();
                continue;
            }

            if (part.IsFileRef)
            {
                var hasLocalTarget = MarkdownParser.TryParseLocalFileLink(part.Target, out var localFile);
                var badge = FileTypeBadgeHelper.Resolve(hasLocalTarget ? localFile.LocalPath : part.Text);
                var len = badge.Glyph.Length + 1 + part.Text.Length;
                if (hasLocalTarget && len > 0)
                {
                    newLinks.Add(new InlineLinkRange(offset, offset + len, FormatLocalFileTooltip(localFile), null, localFile));
                }
                offset += len;
                continue;
            }

            if (part.IsCode)
            {
                var formattedLen = FormatInlineText(part).Length;
                var coreTextLen = part.Text.Length;
                if (mdTb is not null && coreTextLen > 0)
                {
                    // Kecualikan \u2009 pembuka/penutup dari range pill agar baris yang terpotong tidak meninggalkan sliver pill kosong
                    mdTb.CodePillRanges.Add((offset + 1, coreTextLen));
                }
                if (part.IsLink && coreTextLen > 0 && MarkdownParser.TryNormalizeExternalUrl(part.Target, out var safeCodeUri) && safeCodeUri is not null)
                {
                    newLinks.Add(new InlineLinkRange(offset + 1, offset + 1 + coreTextLen, safeCodeUri.AbsoluteUri, safeCodeUri.AbsoluteUri, null));
                }
                offset += formattedLen;
                continue;
            }

            var textLen = FormatInlineText(part).Length;
            if (part.IsLink && textLen > 0 && MarkdownParser.TryNormalizeExternalUrl(part.Target, out var safeUri) && safeUri is not null)
            {
                newLinks.Add(new InlineLinkRange(offset, offset + textLen, safeUri.AbsoluteUri, safeUri.AbsoluteUri, null));
            }
            offset += textLen;
        }

        if (mdTb is not null && (mdTb.CodePillRanges.Count > 0 || prevPillCount > 0))
        {
            mdTb.InvalidateBackdrop();
        }

        if (newLinks.Count == 0)
        {
            if (InlineLinkStates.TryGetValue(tb, out var existing))
            {
                existing.Links.Clear();
                existing.PressedLink = null;
                if (existing.HoverLink.HasValue)
                {
                    existing.HoverLink = null;
                    tb.ClearValue(CursorProperty);
                    ToolTip.SetTip(tb, null);
                    if (mdTb is not null && mdTb.HoveredLinkRange.HasValue)
                    {
                        mdTb.HoveredLinkRange = null;
                        mdTb.InvalidateBackdrop();
                    }
                }
            }
            return;
        }

        var state = InlineLinkStates.GetOrCreateValue(tb);
        state.Links.Clear();
        state.Links.AddRange(newLinks);

        if (!state.HandlersAttached)
        {
            state.HandlersAttached = true;
            tb.AddHandler(InputElement.PointerMovedEvent, (_, e) => OnInlinePointerMoved(tb, state, e), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
            tb.AddHandler(InputElement.PointerExitedEvent, (_, _) => OnInlinePointerExited(tb, state), RoutingStrategies.Bubble, handledEventsToo: true);
            tb.AddHandler(InputElement.PointerPressedEvent, (_, e) => OnInlinePointerPressed(tb, state, e), RoutingStrategies.Tunnel, handledEventsToo: true);
            tb.AddHandler(InputElement.PointerReleasedEvent, (_, e) => OnInlinePointerReleased(tb, state, e), RoutingStrategies.Bubble, handledEventsToo: true);
        }
    }

    private static bool TryGetLinkAtPoint(SelectableTextBlock tb, InlineLinkState state, Point point, out InlineLinkRange found)
    {
        found = default;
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
                found = link;
                return true;
            }
        }

        return false;
    }

    private static void OnInlinePointerMoved(SelectableTextBlock tb, InlineLinkState state, PointerEventArgs e)
    {
        var mdTb = tb as MarkdownTextBlock;
        if (TryGetLinkAtPoint(tb, state, e.GetPosition(tb), out var link))
        {
            if (!state.HoverLink.HasValue || state.HoverLink.Value != link)
            {
                state.HoverLink = link;
                tb.Cursor = LinkHandCursor;
                ToolTip.SetTip(tb, link.Tooltip);
                if (mdTb is not null)
                {
                    mdTb.HoveredLinkRange = link.LocalFile.HasValue ? (link.Start, link.End - link.Start) : null;
                    mdTb.InvalidateBackdrop();
                }
            }
        }
        else if (state.HoverLink.HasValue)
        {
            state.HoverLink = null;
            tb.ClearValue(CursorProperty);
            ToolTip.SetTip(tb, null);
            if (mdTb is not null && mdTb.HoveredLinkRange.HasValue)
            {
                mdTb.HoveredLinkRange = null;
                mdTb.InvalidateBackdrop();
            }
        }
    }

    private static void OnInlinePointerExited(SelectableTextBlock tb, InlineLinkState state)
    {
        if (state.HoverLink.HasValue)
        {
            state.HoverLink = null;
            tb.ClearValue(CursorProperty);
            ToolTip.SetTip(tb, null);
            if (tb is MarkdownTextBlock mdTb && mdTb.HoveredLinkRange.HasValue)
            {
                mdTb.HoveredLinkRange = null;
                mdTb.InvalidateBackdrop();
            }
        }
    }

    private static void OnInlinePointerPressed(SelectableTextBlock tb, InlineLinkState state, PointerPressedEventArgs e)
    {
        state.PressedLink = null;
        if (e.ClickCount != 1)
        {
            return;
        }

        var pt = e.GetCurrentPoint(tb);
        if (!pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (TryGetLinkAtPoint(tb, state, pt.Position, out var link))
        {
            state.PressedLink = link;
            state.PressedPoint = pt.Position;
        }
    }

    private static void OnInlinePointerReleased(SelectableTextBlock tb, InlineLinkState state, PointerReleasedEventArgs e)
    {
        var pressedLink = state.PressedLink;
        var pressedPoint = state.PressedPoint;
        state.PressedLink = null;

        if (!pressedLink.HasValue || e.InitialPressMouseButton != MouseButton.Left)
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

        if (TryGetLinkAtPoint(tb, state, releasePoint, out var releasedLink))
        {
            if (releasedLink.LocalFile is { } lf)
            {
                if (TopLevel.GetTopLevel(tb)?.DataContext is MainWindowViewModel vm)
                {
                    vm.OpenLocalFileInSidePanel(lf.LocalPath, lf.StartLine, lf.EndLine);
                }
            }
            else if (!string.IsNullOrWhiteSpace(releasedLink.ExternalUrl))
            {
                OpenExternalUrl(releasedLink.ExternalUrl);
            }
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

    private (Border Visual, CodeBlockEditorControl CodeEditor, CodeBlockState State) CreateCodeBlock(MdBlock block, FontFamily mono, double baseSize)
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

        var codeEditor = new CodeBlockEditorControl(mono, Math.Max(10.0, baseSize - 1.0));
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
        List<List<HighlightToken>>? highlighted = null;
        try
        {
            highlighted = await Task.Run(
                () => CodeSyntaxHighlighter.HighlightCode(codeText, language),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Dibatalkan saat blok dilepas atau versi kode berubah; state direset di blok finally pada UI thread
        }
        catch
        {
            // Abaikan error syntax highlighter; state tetap direset dengan aman di blok finally pada UI thread
        }
        finally
        {
            // Seluruh akses pembacaan/penulisan state UI (HighlightVersion, HighlightInFlight, SetHighlightedLines)
            // wajib dijalankan di UI thread agar bebas cross-thread race condition
            var result = highlighted;
            void ApplyOrResetOnUiThread()
            {
                if (entry.CodeState is not { } st || st.HighlightVersion != expectedHighlightVersion)
                {
                    return;
                }

                st.HighlightInFlight = false;

                if (ct.IsCancellationRequested ||
                    result is null ||
                    result.Count == 0 ||
                    entry.CodeEditor is null ||
                    VisualRoot is null)
                {
                    return;
                }

                entry.CodeEditor.SetHighlightedLines(result);
                st.HighlightCompleted = true;
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                ApplyOrResetOnUiThread();
            }
            else
            {
                Dispatcher.UIThread.Post(ApplyOrResetOnUiThread, DispatcherPriority.Background);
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
                    Child = WrapWithPillBackdrop(tb)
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
                    12,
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
