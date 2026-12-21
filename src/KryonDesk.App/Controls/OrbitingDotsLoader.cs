using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace KryonDesk.App.Controls;

// Loader 3 titik bergaya "Gemini Thinking" (orbit -> flip -> sejajar -> lompat berurutan) dengan ritme tenang & halus
public sealed class OrbitingDotsLoader : Control
{
    private const double CycleSeconds = 4.2;

    private readonly SolidColorBrush[] _brushes =
    [
        new(Color.Parse("#60a5fa")),
        new(Color.Parse("#818cf8")),
        new(Color.Parse("#a78bfa"))
    ];

    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private readonly List<Visual> _trackedAncestors = [];
    private bool _isAttached;

    public OrbitingDotsLoader()
    {
        Width = 24;
        Height = 14;
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _timer.Tick += (_, _) =>
        {
            if (!_isAttached || !IsEffectivelyVisible || !IsEnabled)
            {
                UpdateTimerState();
                return;
            }
            InvalidateVisual();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        AttachAncestorVisibilityWatchers();
        UpdateTimerState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        DetachAncestorVisibilityWatchers();
        UpdateTimerState();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty || change.Property == IsEnabledProperty)
        {
            UpdateTimerState();
        }
    }

    private void AttachAncestorVisibilityWatchers()
    {
        DetachAncestorVisibilityWatchers();
        var current = this.GetVisualParent();
        var hops = 0;
        while (current is not null && hops < 12)
        {
            current.PropertyChanged += OnAncestorPropertyChanged;
            _trackedAncestors.Add(current);
            current = current.GetVisualParent();
            hops++;
        }
    }

    private void DetachAncestorVisibilityWatchers()
    {
        foreach (var ancestor in _trackedAncestors)
        {
            ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        }
        _trackedAncestors.Clear();
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == IsVisibleProperty)
        {
            UpdateTimerState();
        }
    }

    private void UpdateTimerState()
    {
        var shouldRun = _isAttached && IsEffectivelyVisible && IsEnabled;
        if (shouldRun)
        {
            if (!_clock.IsRunning) _clock.Start();
            if (!_timer.IsEnabled) _timer.Start();
        }
        else
        {
            _timer.Stop();
            _clock.Stop();
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width > 0 ? Bounds.Width : 24;
        var h = Bounds.Height > 0 ? Bounds.Height : 14;
        var cx = w * 0.5;
        var cy = h * 0.54;
        var baseRadius = Math.Clamp(Math.Min(w * 0.10, h * 0.18), 1.8, 3.2);
        var orbitRx = w * 0.30;
        var orbitRy = h * 0.24;
        var spacing = w * 0.31;
        var jumpAmp = h * 0.28;

        var t = (_clock.Elapsed.TotalSeconds % CycleSeconds) / CycleSeconds;

        Span<(double X, double Y, double Radius, double Opacity, int Index)> dots = stackalloc (double, double, double, double, int)[3];

        for (var i = 0; i < 3; i++)
        {
            var baseAngle = i * (2.0 * Math.PI / 3.0);
            var alignX = (i - 1) * spacing;
            double x;
            double y;
            double scale = 1.0;
            double opacity = 1.0;

            if (t < 0.34)
            {
                // Fase 1 (~1.43s): Orbit mengelilingi pusat dengan lembut
                var p = SmootherStep(t / 0.34);
                var angle = baseAngle + p * 2.0 * Math.PI;
                x = Math.Cos(angle) * orbitRx;
                y = Math.Sin(angle) * orbitRy;
                var depth = (Math.Sin(angle) + 1.0) * 0.5;
                scale = 0.84 + depth * 0.26;
                opacity = 0.72 + depth * 0.28;
            }
            else if (t < 0.54)
            {
                // Fase 2 (~0.84s): Flip bertukar sisi membentuk busur halus
                var p = SmootherStep((t - 0.34) / 0.20);
                var startX = Math.Cos(baseAngle) * orbitRx;
                var startY = Math.Sin(baseAngle) * orbitRy;
                var flippedX = i == 0 ? spacing : i == 2 ? -spacing : 0;
                var arcSign = i == 0 ? -1.0 : i == 2 ? 1.0 : -0.45;
                var arc = Math.Sin(Math.PI * p) * orbitRy * 0.95 * arcSign;
                x = Lerp(startX, flippedX, p);
                y = Lerp(startY, 0, p) + arc;
                scale = 0.94 + 0.10 * Math.Sin(Math.PI * p);
                opacity = 0.88 + 0.12 * Math.Sin(Math.PI * p);
            }
            else if (t < 0.68)
            {
                // Fase 3 (~0.59s): Meluncur sejajar rapi dalam satu garis horizontal
                var p = SmootherStep((t - 0.54) / 0.14);
                var prevX = i == 0 ? spacing : i == 2 ? -spacing : 0;
                x = Lerp(prevX, alignX, p);
                y = 0;
                scale = 1.0;
                opacity = 1.0;
            }
            else if (t < 0.88)
            {
                // Fase 4 (~0.84s): Lompat gelombang lembut berurutan kiri -> tengah -> kanan
                var p = (t - 0.68) / 0.20;
                var staggerStart = i * 0.18;
                var local = Math.Clamp((p - staggerStart) / 0.62, 0.0, 1.0);
                var hop = Math.Pow(Math.Sin(Math.PI * local), 1.4);
                x = alignX;
                y = -hop * jumpAmp;
                scale = 1.0 + hop * 0.12;
                opacity = 1.0;
            }
            else
            {
                // Fase 5 (~0.50s): Kembali tenang ke posisi awal orbit tanpa hentakan
                var p = SmootherStep((t - 0.88) / 0.12);
                var targetX = Math.Cos(baseAngle) * orbitRx;
                var targetY = Math.Sin(baseAngle) * orbitRy;
                var targetDepth = (Math.Sin(baseAngle) + 1.0) * 0.5;
                x = Lerp(alignX, targetX, p);
                y = Lerp(0, targetY, p);
                scale = Lerp(1.0, 0.84 + targetDepth * 0.26, p);
                opacity = Lerp(1.0, 0.72 + targetDepth * 0.28, p);
            }

            dots[i] = (cx + x, cy + y, baseRadius * scale, Math.Clamp(opacity, 0.2, 1.0), i);
        }

        // Urutkan berdasarkan Y agar titik depan selalu tampil di atas titik belakang
        for (var a = 0; a < 2; a++)
        {
            for (var b = a + 1; b < 3; b++)
            {
                if (dots[b].Y < dots[a].Y)
                {
                    (dots[a], dots[b]) = (dots[b], dots[a]);
                }
            }
        }

        for (var i = 0; i < 3; i++)
        {
            var d = dots[i];
            var brush = _brushes[d.Index];
            brush.Opacity = d.Opacity;
            context.DrawEllipse(brush, null, new Point(d.X, d.Y), d.Radius, d.Radius);
        }
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    // Quintic smootherstep (C2 continuous) agar percepatan & perlambatan bebas hentakan
    private static double SmootherStep(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return t * t * t * (t * (t * 6.0 - 15.0) + 10.0);
    }
}
