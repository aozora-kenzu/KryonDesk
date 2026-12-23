using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace KryonDesk.App.Controls;

// Indikator cincin pemakaian konteks di sisi kanan bawah floating composer
public sealed class ContextRingControl : Control
{
    public static readonly StyledProperty<double> RatioProperty =
        AvaloniaProperty.Register<ContextRingControl, double>(nameof(Ratio), defaultValue: 0);

    public static readonly StyledProperty<IBrush?> ArcBrushProperty =
        AvaloniaProperty.Register<ContextRingControl, IBrush?>(nameof(ArcBrush));

    public double Ratio
    {
        get => GetValue(RatioProperty);
        set => SetValue(RatioProperty, Math.Clamp(value, 0, 1));
    }

    public IBrush? ArcBrush
    {
        get => GetValue(ArcBrushProperty);
        set => SetValue(ArcBrushProperty, value);
    }

    static ContextRingControl()
    {
        AffectsRender<ContextRingControl>(RatioProperty, ArcBrushProperty);
        WidthProperty.OverrideDefaultValue<ContextRingControl>(18);
        HeightProperty.OverrideDefaultValue<ContextRingControl>(18);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 2) return;

        var center = new Point(Bounds.Width / 2.0, Bounds.Height / 2.0);
        var radius = (size - 3.0) / 2.0;

        var trackPen = new Pen(new SolidColorBrush(Color.Parse("#2f2f38")), 2.0);
        context.DrawEllipse(null, trackPen, center, radius, radius);

        var clamped = Math.Clamp(Ratio, 0, 1);
        if (clamped <= 0.005) return;

        var brush = ArcBrush ?? new SolidColorBrush(Color.Parse(clamped switch
        {
            >= 0.85 => "#f87171",
            >= 0.65 => "#fbbf24",
            _ => "#9a9aa6"
        }));
        var arcPen = new Pen(brush, 2.0, lineCap: PenLineCap.Round);

        if (clamped >= 0.999)
        {
            context.DrawEllipse(null, arcPen, center, radius, radius);
            return;
        }

        var angleRad = (clamped * 360.0 - 90.0) * Math.PI / 180.0;
        var startPt = new Point(center.X, center.Y - radius);
        var endPt = new Point(center.X + radius * Math.Cos(angleRad), center.Y + radius * Math.Sin(angleRad));

        var fig = new PathFigure { StartPoint = startPt, IsClosed = false };
        fig.Segments!.Add(new ArcSegment
        {
            Point = endPt,
            Size = new Size(radius, radius),
            IsLargeArc = clamped > 0.5,
            SweepDirection = SweepDirection.Clockwise
        });

        var geo = new PathGeometry();
        geo.Figures!.Add(fig);
        context.DrawGeometry(null, arcPen, geo);
    }
}
