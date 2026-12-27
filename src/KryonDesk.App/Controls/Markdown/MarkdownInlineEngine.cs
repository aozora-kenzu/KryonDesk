using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using KryonDesk.App.Services;
using KryonDesk.App.ViewModels;
using KryonDesk.Core.Markdown;

namespace KryonDesk.App.Controls.Markdown;

// Engine rendering inline teks Markdown: pill inline-code backdrop, link hit-testing, file-link badge, dan live font update
internal static class MarkdownInlineEngine
{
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
    internal sealed class MarkdownTextBlock : SelectableTextBlock
    {
        protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

        public List<(int Start, int Length)> CodePillRanges { get; } = [];
        public (int Start, int Length)? HoveredLinkRange { get; set; }
        public (int Start, int Length)? HoveredExternalLinkRange { get; set; }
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
        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var layout = target.TextLayout;
            if (layout is null ||
                (target.CodePillRanges.Count == 0 && !target.HoveredLinkRange.HasValue && !target.HoveredExternalLinkRange.HasValue))
            {
                return;
            }

            var padX = target.Padding.Left;
            var padY = target.Padding.Top;
            var codePillBg = AppChatAppearanceManager.InlineCodeBgBrush;
            var codePillBorder = AppChatAppearanceManager.InlineCodeBorderPen;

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
                        context.DrawRectangle(codePillBg, codePillBorder, pillRect, 4.5, 4.5);
                    }
                }
                catch
                {
                    // Abaikan range sementara yang belum sinkron saat streaming
                }
            }

            if (target.HoveredLinkRange is var (hStart, hLen) && hLen > 0)
            {
                var hoverBg = AppChatAppearanceManager.HoverLinkBgBrush;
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
                        context.DrawRectangle(hoverBg, null, hoverRect, 4.0, 4.0);
                    }
                }
                catch
                {
                    // Abaikan range sementara yang belum sinkron saat streaming
                }
            }

            if (target.HoveredExternalLinkRange is var (uStart, uLen) && uLen > 0)
            {
                var underlinePen = AppChatAppearanceManager.HoverLinkUnderlinePen;
                try
                {
                    foreach (var r in layout.HitTestTextRange(uStart, uLen))
                    {
                        if (r.Width <= 0 || r.Height <= 0) continue;
                        var y = r.Bottom + padY - 1.5;
                        context.DrawLine(underlinePen, new Point(r.X + padX, y), new Point(r.Right + padX, y));
                    }
                }
                catch
                {
                    // Abaikan range sementara yang belum sinkron saat streaming
                }
            }
        }
    }

    private static readonly ConditionalWeakTable<SelectableTextBlock, InlineLinkState> InlineLinkStates = new();
    private static readonly Cursor LinkHandCursor = new(StandardCursorType.Hand);
    private static WeakReference<SelectableTextBlock>? _activeHoveredBlock;
    private static int _lineBreakTextLength;

    public static IBrush BrushHex(string hex) => CodeSyntaxHighlighter.GetCachedBrush(hex, Brushes.LightGray);

    public static Control WrapWithPillBackdrop(SelectableTextBlock tb)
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

    public static SelectableTextBlock CreateInlineText(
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

    public static void ApplyFontSize(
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

    public static void ApplyFontFamily(SelectableTextBlock tb, FontFamily mono)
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

    public static void ApplyFontToVisualDescendants(Control root, FontFamily mono)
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

    public static void UpdateInlinesInPlace(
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
                if (!MarkdownBlockEquality.InlineEqual(previousParts[i], nextParts[i]))
                {
                    prefixMatches = false;
                    break;
                }
            }

            if (prefixMatches &&
                MarkdownBlockEquality.InlineStyleEqual(previousParts[lastIdx], nextParts[lastIdx]) &&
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
            while (commonPrefix < limit && MarkdownBlockEquality.InlineEqual(previousParts[commonPrefix], nextParts[commonPrefix]))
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

        var boldColor = AppChatAppearanceManager.BoldTextBrush;
        var boldWeight = AppChatAppearanceManager.CurrentBoldFontWeight;
        var codeFg = AppChatAppearanceManager.InlineCodeTextBrush;
        var fileLocalFg = AppChatAppearanceManager.AccentBrush;
        var fileFg = BrushHex("#7dd3fc");
        var linkFg = AppChatAppearanceManager.AccentBrush;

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
                    FontWeight = boldWeight,
                    Foreground = BrushHex(badge.ColorHex)
                };

                var nameRun = new Run(part.Text)
                {
                    FontFamily = mono,
                    FontWeight = part.IsBold ? boldWeight : FontWeight.Medium,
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
                    FontWeight = part.IsBold ? boldWeight : baseWeight,
                    FontStyle = part.IsItalic ? FontStyle.Italic : FontStyle.Normal,
                    Foreground = codeFg
                };

                ApplyTextDecorations(codeRun, part);
                inlines.Add(codeRun);
                continue;
            }

            var run = new Run(FormatInlineText(part))
            {
                FontFamily = mono,
                FontWeight = part.IsBold ? boldWeight : baseWeight,
                FontStyle = part.IsItalic ? FontStyle.Italic : FontStyle.Normal,
                Foreground = part.IsLink ? linkFg
                    : part.IsBold ? boldColor
                    : baseColor
            };

            ApplyTextDecorations(run, part);
            inlines.Add(run);
        }

        SyncInlineLinkTargets(tb, nextParts);
    }

    public static void ApplyAppearance(
        SelectableTextBlock tb,
        IReadOnlyList<MdInline>? parts,
        FontWeight baseWeight,
        string baseColorHex)
    {
        var baseColor = BrushHex(baseColorHex);
        var boldColor = AppChatAppearanceManager.BoldTextBrush;
        var boldWeight = AppChatAppearanceManager.CurrentBoldFontWeight;
        var codeFg = AppChatAppearanceManager.InlineCodeTextBrush;
        var fileLocalFg = AppChatAppearanceManager.AccentBrush;
        var fileFg = BrushHex("#7dd3fc");
        var linkFg = AppChatAppearanceManager.AccentBrush;

        tb.Foreground = baseColor;
        tb.FontWeight = baseWeight;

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
                    var hasLocalTarget = MarkdownParser.TryParseLocalFileLink(part.Target, out _);
                    if (tb.Inlines[inlineIdx] is Run glyphRun)
                    {
                        glyphRun.FontWeight = boldWeight;
                    }
                    if (inlineIdx + 1 < tb.Inlines.Count && tb.Inlines[inlineIdx + 1] is Run nameRun)
                    {
                        nameRun.FontWeight = part.IsBold ? boldWeight : FontWeight.Medium;
                        nameRun.Foreground = hasLocalTarget ? fileLocalFg : fileFg;
                    }
                    inlineIdx += 2;
                    continue;
                }

                if (tb.Inlines[inlineIdx] is Run run)
                {
                    run.FontWeight = part.IsBold ? boldWeight : baseWeight;
                    run.Foreground = part.IsCode ? codeFg
                        : part.IsLink ? linkFg
                        : part.IsBold ? boldColor
                        : baseColor;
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

    private static void ApplyTextDecorations(Run run, MdInline part)
    {
        // URL/link tidak lagi bergaris bawah permanen; garis bawah digambar di backdrop hanya saat di-hover
        if (part.IsStrikethrough)
        {
            run.TextDecorations = TextDecorations.Strikethrough;
        }
    }

    private static int InlineRunCount(MdInline part) => part.IsFileRef ? 2 : 1;

    private static int CountRenderedInlines(IReadOnlyList<MdInline> parts)
    {
        var count = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            count += InlineRunCount(parts[i]);
        }
        return count;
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
                    tb.ClearValue(InputElement.CursorProperty);
                    ToolTip.SetTip(tb, null);
                    if (mdTb is not null && (mdTb.HoveredLinkRange.HasValue || mdTb.HoveredExternalLinkRange.HasValue))
                    {
                        mdTb.HoveredLinkRange = null;
                        mdTb.HoveredExternalLinkRange = null;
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
            // PointerExited adalah Direct event di Avalonia (tidak pernah terpicu bila memakai RoutingStrategies.Bubble)
            tb.PointerExited += (_, _) => OnInlinePointerExited(tb, state);
            tb.DetachedFromVisualTree += (_, _) => OnInlinePointerExited(tb, state);
            tb.AddHandler(InputElement.PointerPressedEvent, (_, e) => OnInlinePointerPressed(tb, state, e), RoutingStrategies.Tunnel, handledEventsToo: true);
            tb.AddHandler(InputElement.PointerReleasedEvent, (_, e) => OnInlinePointerReleased(tb, state, e), RoutingStrategies.Bubble, handledEventsToo: true);
        }
    }

    private static bool TryGetLinkAtPoint(SelectableTextBlock tb, InlineLinkState state, Point point, out InlineLinkRange found)
    {
        found = default;
        if (state.Links.Count == 0) return false;

        var layout = tb.TextLayout;
        if (layout is null) return false;

        var pad = tb.Padding;
        var textPoint = new Point(point.X - pad.Left, point.Y - pad.Top);
        if (textPoint.X < 0 || textPoint.Y < 0) return false;

        var hit = layout.HitTestPoint(textPoint);
        if (!hit.IsInside) return false;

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
            // Pastikan hanya satu blok link file yang aktif ter-hover pada satu waktu
            if (_activeHoveredBlock is not null &&
                _activeHoveredBlock.TryGetTarget(out var prevTb) &&
                !ReferenceEquals(prevTb, tb))
            {
                ClearHoverState(prevTb);
            }

            if (!state.HoverLink.HasValue || state.HoverLink.Value != link)
            {
                state.HoverLink = link;
                tb.Cursor = LinkHandCursor;
                ToolTip.SetTip(tb, link.Tooltip);
                if (mdTb is not null)
                {
                    if (link.LocalFile.HasValue)
                    {
                        mdTb.HoveredLinkRange = (link.Start, link.End - link.Start);
                        mdTb.HoveredExternalLinkRange = null;
                    }
                    else
                    {
                        mdTb.HoveredLinkRange = null;
                        mdTb.HoveredExternalLinkRange = (link.Start, link.End - link.Start);
                    }
                    mdTb.InvalidateBackdrop();
                }
            }
            _activeHoveredBlock = new WeakReference<SelectableTextBlock>(tb);
        }
        else if (state.HoverLink.HasValue)
        {
            ClearHoverState(tb, state);
        }
    }

    private static void OnInlinePointerExited(SelectableTextBlock tb, InlineLinkState state)
        => ClearHoverState(tb, state);

    private static void ClearHoverState(SelectableTextBlock tb, InlineLinkState? knownState = null)
    {
        var state = knownState;
        if (state is null && !InlineLinkStates.TryGetValue(tb, out state))
        {
            return;
        }

        if (state.HoverLink.HasValue)
        {
            state.HoverLink = null;
            tb.ClearValue(InputElement.CursorProperty);
            ToolTip.SetTip(tb, null);
        }

        if (tb is MarkdownTextBlock mdTb && (mdTb.HoveredLinkRange.HasValue || mdTb.HoveredExternalLinkRange.HasValue))
        {
            mdTb.HoveredLinkRange = null;
            mdTb.HoveredExternalLinkRange = null;
            mdTb.InvalidateBackdrop();
        }

        if (_activeHoveredBlock is not null &&
            _activeHoveredBlock.TryGetTarget(out var activeTb) &&
            ReferenceEquals(activeTb, tb))
        {
            _activeHoveredBlock = null;
        }
    }

    private static void OnInlinePointerPressed(SelectableTextBlock tb, InlineLinkState state, PointerPressedEventArgs e)
    {
        state.PressedLink = null;
        if (e.ClickCount != 1) return;

        var pt = e.GetCurrentPoint(tb);
        if (!pt.Properties.IsLeftButtonPressed) return;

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

        if (!pressedLink.HasValue || e.InitialPressMouseButton != MouseButton.Left) return;

        var releasePoint = e.GetPosition(tb);
        if (Math.Abs(releasePoint.X - pressedPoint.X) > 6.0 || Math.Abs(releasePoint.Y - pressedPoint.Y) > 6.0) return;
        if (!string.IsNullOrEmpty(tb.SelectedText)) return;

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
}
