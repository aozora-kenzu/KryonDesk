using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KryonDesk.App.Services;
using KryonDesk.App.ViewModels;
using KryonDesk.Core.Models;

namespace KryonDesk.App.Controls;

// Loader vektor 3 kotak bersudut membulat yang bergeser searah jarum jam pada grid 2x2 (khusus indikator aktif Kartu Task Steps)
public sealed class SlidingBlocksLoader : Control
{
    private const double StepDurationSeconds = 0.42;
    private const double ActiveSlideFraction = 0.82;

    // Gunakan ImmutableSolidColorBrush statis agar Render() bebas mutasi properti brush
    private static readonly ImmutableSolidColorBrush DefaultBrush = new(Color.Parse("#d4d4d8"));
    private static readonly ImmutableSolidColorBrush ColorfulBrush = new(Color.Parse("#60a5fa"));

    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private readonly List<Visual> _trackedAncestors = [];
    private MainWindowViewModel? _subscribedVm;
    private bool _isAttached;
    private bool _cachedCanAnimate = true;

    public SlidingBlocksLoader()
    {
        Width = 14;
        Height = 14;
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _timer.Tick += (_, _) =>
        {
            if (!_isAttached || !IsEffectivelyVisible || !IsEnabled || !_cachedCanAnimate)
            {
                UpdateTimerState();
                InvalidateVisual();
                return;
            }
            InvalidateVisual();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        AppIconThemeManager.ModeChanged += OnIconColorModeChanged;
        AttachAncestorVisibilityWatchers();
        AttachAnimationVmWatcher();
        RefreshCanAnimate();
        UpdateTimerState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        AppIconThemeManager.ModeChanged -= OnIconColorModeChanged;
        DetachAncestorVisibilityWatchers();
        DetachAnimationVmWatcher();
        UpdateTimerState();
    }

    private void OnIconColorModeChanged(IconColorMode _) => InvalidateVisual();

    private void RefreshCanAnimate()
    {
        var reducedMotion = _subscribedVm is not null
            ? _subscribedVm.ReducedMotion
            : (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel vm && vm.ReducedMotion);
        _cachedCanAnimate = AppAnimationPolicy.ShouldAnimate(reducedMotion);
    }

    private void AttachAnimationVmWatcher()
    {
        DetachAnimationVmWatcher();
        if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel vm)
        {
            _subscribedVm = vm;
            _subscribedVm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    private void DetachAnimationVmWatcher()
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.PropertyChanged -= OnVmPropertyChanged;
            _subscribedVm = null;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.ForceSmoothAnimations) or nameof(MainWindowViewModel.ReducedMotion))
        {
            RefreshCanAnimate();
            UpdateTimerState();
            InvalidateVisual();
        }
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
        while (current is not null)
        {
            current.PropertyChanged += OnAncestorPropertyChanged;
            _trackedAncestors.Add(current);
            current = current.GetVisualParent();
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
        if (_isAttached) RefreshCanAnimate();
        var shouldRun = _isAttached && IsEffectivelyVisible && IsEnabled && _cachedCanAnimate;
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
        var w = Bounds.Width > 0 ? Bounds.Width : 14.0;
        var h = Bounds.Height > 0 ? Bounds.Height : 14.0;
        var side = Math.Min(w, h);
        var originX = (w - side) * 0.5;
        var originY = (h - side) * 0.5;

        var pad = side * 0.05;
        var gap = side * 0.14;
        var blockSize = (side - 2.0 * pad - gap) * 0.5;
        var stride = blockSize + gap;
        var radius = Math.Max(1.0, blockSize * 0.24);
        var brush = AppIconThemeManager.IsColorfulEnabled ? ColorfulBrush : DefaultBrush;

        (double X, double Y) b0;
        (double X, double Y) b1;
        (double X, double Y) b2;

        if (!_cachedCanAnimate)
        {
            // Posisi statis awal: Kiri-Atas, Kiri-Bawah, Kanan-Bawah (Kanan-Atas kosong)
            b0 = (0.0, 0.0);
            b1 = (0.0, 1.0);
            b2 = (1.0, 1.0);
        }
        else
        {
            var cycle = 4.0 * StepDurationSeconds;
            var phase = (_clock.Elapsed.TotalSeconds % cycle) / StepDurationSeconds;
            var step = (int)Math.Floor(phase) % 4;
            var localT = phase - Math.Floor(phase);
            var moveT = localT < ActiveSlideFraction ? EaseInOutCubic(localT / ActiveSlideFraction) : 1.0;

            (b0, b1, b2) = step switch
            {
                0 => ((moveT, 0.0), (0.0, 1.0), (1.0, 1.0)),
                1 => ((1.0, 0.0), (0.0, 1.0 - moveT), (1.0, 1.0)),
                2 => ((1.0, 0.0), (0.0, 0.0), (1.0 - moveT, 1.0)),
                _ => ((1.0, moveT), (0.0, 0.0), (0.0, 1.0))
            };
        }

        DrawBlock(context, brush, originX, originY, pad, stride, blockSize, radius, b0.X, b0.Y);
        DrawBlock(context, brush, originX, originY, pad, stride, blockSize, radius, b1.X, b1.Y);
        DrawBlock(context, brush, originX, originY, pad, stride, blockSize, radius, b2.X, b2.Y);
    }

    private static void DrawBlock(
        DrawingContext context,
        IBrush brush,
        double originX,
        double originY,
        double pad,
        double stride,
        double blockSize,
        double radius,
        double gx,
        double gy)
    {
        var rect = new Rect(
            originX + pad + gx * stride,
            originY + pad + gy * stride,
            blockSize,
            blockSize);
        context.DrawRectangle(brush, null, new RoundedRect(rect, radius));
    }

    private static double EaseInOutCubic(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return t < 0.5
            ? 4.0 * t * t * t
            : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) * 0.5;
    }
}
