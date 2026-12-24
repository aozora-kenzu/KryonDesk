using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace KryonDesk.App.Controls;

// SelectableTextBlock dengan margin keamanan lebar saat MeasureOverride agar perbedaan subpixel/DPI/caret
// antara tahap Measure dan Arrange di Avalonia tidak memicu word-wrap ekstra (mis. terpotong di "C:" atau "CLI-")
public sealed class SafeSelectableTextBlock : SelectableTextBlock
{
    private const double WidthSafetyBuffer = 4.0;

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (TextWrapping == TextWrapping.NoWrap)
        {
            return base.MeasureOverride(availableSize);
        }

        var hasFiniteWidth = !double.IsInfinity(availableSize.Width) && !double.IsNaN(availableSize.Width);
        var measureConstraint = hasFiniteWidth && availableSize.Width > WidthSafetyBuffer * 2
            ? new Size(availableSize.Width - WidthSafetyBuffer, availableSize.Height)
            : availableSize;

        var measured = base.MeasureOverride(measureConstraint);
        if (measured.Width <= 0)
        {
            return measured;
        }

        var safeWidth = Math.Ceiling(measured.Width) + WidthSafetyBuffer;
        if (hasFiniteWidth)
        {
            safeWidth = Math.Min(availableSize.Width, safeWidth);
        }

        return new Size(safeWidth, Math.Ceiling(measured.Height));
    }
}
