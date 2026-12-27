using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using KryonDesk.App.Services;
using KryonDesk.Core.Markdown;

namespace KryonDesk.App.Controls.Markdown;

internal sealed class RenderedTableState
{
    public int RowCount { get; init; }
    public int ColCount { get; init; }
    public List<List<SelectableTextBlock>> CellBlocks { get; init; } = [];
    public List<List<List<MdInline>>> CellInlines { get; init; } = [];
    public ResponsiveTableHost? Host { get; init; }
}

// Host tabel responsif: menyesuaikan lebar Grid terhadap lebar viewport nyata agar sel membungkus teks (wrap)
// tanpa terpotong; hanya mengaktifkan horizontal scroll non-overlay bila jumlah kolom benar-benar melebihi viewport.
internal sealed class ResponsiveTableHost : Decorator
{
    private readonly ScrollViewer _scroller;
    private readonly Grid _grid;
    private MarkdownTableLayoutPlan _plan;

    public ResponsiveTableHost(ScrollViewer scroller, Grid grid, MarkdownTableLayoutPlan plan)
    {
        _scroller = scroller;
        _grid = grid;
        _plan = plan;
        Child = scroller;

        // Dukung Shift+MouseWheel untuk scroll horizontal halus saat tabel ekstra lebar
        _scroller.AddHandler(
            InputElement.PointerWheelChangedEvent,
            OnPointerWheelChanged,
            Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    public void UpdatePlan(MarkdownTableLayoutPlan plan)
    {
        _plan = plan;
        InvalidateMeasure();
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        var maxX = Math.Max(0, _scroller.Extent.Width - _scroller.Viewport.Width);
        if (maxX <= 0.5) return;

        var delta = (Math.Abs(e.Delta.X) > 0.01 ? -e.Delta.X : -e.Delta.Y) * 48.0;
        var nextX = Math.Clamp(_scroller.Offset.X + delta, 0, maxX);
        _scroller.Offset = new Vector(nextX, _scroller.Offset.Y);
        e.Handled = true;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var viewportW = availableSize.Width;
        if (!double.IsNaN(viewportW) && !double.IsInfinity(viewportW) && viewportW > 0)
        {
            var targetWidth = _plan.ResolveTargetWidth(viewportW);
            var needsHorizontal = _plan.NeedsHorizontalScroll(viewportW);

            if (Math.Abs(_grid.Width - targetWidth) > 0.5)
            {
                _grid.Width = targetWidth;
            }

            // Hanya aktifkan scrollbar horizontal non-overlay ketika tabel memang lebih lebar daripada viewport
            var desiredVisibility = needsHorizontal ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            if (_scroller.HorizontalScrollBarVisibility != desiredVisibility)
            {
                _scroller.HorizontalScrollBarVisibility = desiredVisibility;
            }
        }

        return base.MeasureOverride(availableSize);
    }
}

internal static class MarkdownTableRenderer
{
    public static (Border Visual, RenderedTableState State) CreateTable(MdBlock block, FontFamily mono, double baseSize)
    {
        if (block.TableRows.Count == 0)
        {
            return (new Border(), new RenderedTableState { RowCount = 0, ColCount = 0 });
        }

        var plan = MarkdownTableLayoutHelper.ComputePlan(block);
        var cols = plan.Columns.Count;
        var grid = new Grid();

        for (var c = 0; c < cols; c++)
        {
            var spec = plan.Columns[c];
            if (spec.IsAuto)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { MinWidth = spec.MinWidth });
            }
            else
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition(spec.Weight, GridUnitType.Star) { MinWidth = spec.MinWidth });
            }
        }

        var borderBrush = MarkdownInlineEngine.BrushHex("#24242a");
        var headerBg = MarkdownInlineEngine.BrushHex("#16161a");
        var rowBg = MarkdownInlineEngine.BrushHex("#0e0e11");
        var cellSize = Math.Max(10.5, baseSize - 0.5);

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            AllowAutoHide = false,
            Content = grid
        };

        var host = new ResponsiveTableHost(scroller, grid, plan);
        var state = new RenderedTableState
        {
            RowCount = block.TableRows.Count,
            ColCount = cols,
            Host = host
        };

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

                var tb = MarkdownInlineEngine.CreateInlineText(
                    cellInlines,
                    mono,
                    cellSize,
                    isHeader ? FontWeight.SemiBold : FontWeight.Normal,
                    isHeader ? AppChatAppearanceManager.Current.BoldTextColor : AppChatAppearanceManager.Current.AssistantTextColor);
                rowBlocks.Add(tb);
                rowInlines.Add([.. cellInlines]);

                var cell = new Border
                {
                    Background = isHeader ? headerBg : rowBg,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(0, 0, c < cols - 1 ? 1 : 0, r < block.TableRows.Count - 1 ? 1 : 0),
                    Padding = new Thickness(10, 7),
                    Child = MarkdownInlineEngine.WrapWithPillBackdrop(tb)
                };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }

            state.CellBlocks.Add(rowBlocks);
            state.CellInlines.Add(rowInlines);
        }

        var border = new Border
        {
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = host
        };

        return (border, state);
    }

    public static void UpdateTableInPlace(RenderedTableState state, MdBlock block, FontFamily mono, double baseSize)
    {
        var cellSize = Math.Max(10.5, baseSize - 0.5);
        var anyChanged = false;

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
                if (MarkdownBlockEquality.InlinesEqual(prevInlines, nextInlines)) continue;

                anyChanged = true;
                MarkdownInlineEngine.UpdateInlinesInPlace(
                    state.CellBlocks[r][c],
                    prevInlines,
                    nextInlines,
                    mono,
                    cellSize,
                    isHeader ? FontWeight.SemiBold : FontWeight.Normal,
                    isHeader ? AppChatAppearanceManager.Current.BoldTextColor : AppChatAppearanceManager.Current.AssistantTextColor);
                state.CellInlines[r][c] = [.. nextInlines];
            }
        }

        if (anyChanged && state.Host is not null)
        {
            state.Host.UpdatePlan(MarkdownTableLayoutHelper.ComputePlan(block));
        }
    }
}
