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

namespace KryonDesk.App.Controls;

// Loader 3 titik KryonDesk (5 fase kontinu pada lintasan lingkaran bulat sejati, tempo 0.80x):
// 1. Orbit Segitiga (2x) -> 2. Gelombang (2x) -> 3. Komet Mengorbit (2x, jarak dot lega) -> 4. Breathing (2x) -> 5. Group Flip (1x)
public sealed class OrbitingDotsLoader : Control
{
    private const double TempoMultiplier = 0.80;

    // Durasi dasar tiap fase & transisi (detik pada tempo 1.0x)
    private const double DurOrbitTriangle = 2.20;
    private const double DurTrans1To2 = 0.35;
    private const double DurWave = 1.90;
    private const double DurTrans2To3 = 0.35;
    private const double DurComet = 2.30;
    private const double DurTrans3To4 = 0.35;
    private const double DurBreathing = 1.90;
    private const double DurTrans4To5 = 0.20;
    private const double DurGroupFlip = 1.80;
    private const double DurTrans5To1 = 0.35;

    private const double BaseCycleSeconds =
        DurOrbitTriangle + DurTrans1To2 +
        DurWave + DurTrans2To3 +
        DurComet + DurTrans3To4 +
        DurBreathing + DurTrans4To5 +
        DurGroupFlip + DurTrans5To1;

    // Jarak sudut antar-titik pada fase Komet (~36° agar 3 dot tampak terpisah lega dan tidak menumpuk)
    private const double CometDotGapRad = 0.63;
    private const double FlipPortion = 0.76;

    // Gunakan ImmutableSolidColorBrush statis agar Render() bebas mutasi properti brush
    private static readonly ImmutableSolidColorBrush[] DotBrushes =
    [
        new(Color.Parse("#60a5fa")),
        new(Color.Parse("#818cf8")),
        new(Color.Parse("#a78bfa"))
    ];

    private static readonly ImmutableSolidColorBrush TrailBrush = new(Color.Parse("#818cf8"));

    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private readonly List<Visual> _trackedAncestors = [];
    private MainWindowViewModel? _subscribedVm;
    private bool _isAttached;
    private bool _cachedCanAnimate = true;

    public OrbitingDotsLoader()
    {
        Width = 24;
        Height = 16;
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
        AttachAncestorVisibilityWatchers();
        AttachAnimationVmWatcher();
        RefreshCanAnimate();
        UpdateTimerState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        DetachAncestorVisibilityWatchers();
        DetachAnimationVmWatcher();
        UpdateTimerState();
    }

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
        // Telusuri seluruh visual ancestor hingga VisualRoot (null) tanpa batas hop agar
        // loader pada pohon visual dalam (mis. ChatView) selalu bangun kembali saat tab aktif lagi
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
        var w = Bounds.Width > 0 ? Bounds.Width : 24;
        var h = Bounds.Height > 0 ? Bounds.Height : 16;
        var cx = w * 0.5;
        var cy = h * 0.5;

        // Lingkaran bulat sejati (rx == ry) agar rotasi tidak lonjong
        var orbitR = Math.Min(w, h) * 0.36;
        var baseRadius = Math.Clamp(Math.Min(w, h) * 0.135, 1.7, 2.7);
        var spacing = Math.Min(w * 0.30, orbitR * 1.28);
        var waveAmp = Math.Min(h * 0.25, orbitR * 0.76);

        // Bila animasi dimatikan (ReducedMotion / OS animation off & ForceSmoothAnimations false), gambar 3 titik statis
        if (!_cachedCanAnimate)
        {
            for (var i = 0; i < 3; i++)
            {
                var x = cx + (i - 1) * spacing;
                context.DrawEllipse(DotBrushes[i], null, new Point(x, cy), baseRadius, baseRadius);
            }
            return;
        }

        var t = (_clock.Elapsed.TotalSeconds * TempoMultiplier) % BaseCycleSeconds;

        Span<(double X, double Y, double Z, double Radius, double Opacity, int Index)> dots =
            stackalloc (double, double, double, double, double, int)[3];

        // Batas waktu kumulatif tiap segmen
        const double t1 = DurOrbitTriangle;
        const double t2 = t1 + DurTrans1To2;
        const double t3 = t2 + DurWave;
        const double t4 = t3 + DurTrans2To3;
        const double t5 = t4 + DurComet;
        const double t6 = t5 + DurTrans3To4;
        const double t7 = t6 + DurBreathing;
        const double t8 = t7 + DurTrans4To5;
        const double t9 = t8 + DurGroupFlip;

        static double TriBaseAngle(int i) => -Math.PI * 0.5 + i * (2.0 * Math.PI / 3.0);
        static double CometBaseAngle(int i) => -Math.PI * 0.5 - i * CometDotGapRad;
        static double CometScale(int i) => i == 0 ? 1.12 : i == 1 ? 0.96 : 0.80;
        static double CometOpacity(int i) => i == 0 ? 1.0 : i == 1 ? 0.88 : 0.72;

        if (t < t1)
        {
            // Fase 1: Orbit Segitiga 2x putaran penuh pada lingkaran bulat sejati
            var p = t / DurOrbitTriangle;
            var angleOffset = EaseInOutBlend(p) * 4.0 * Math.PI;
            for (var i = 0; i < 3; i++)
            {
                var a = TriBaseAngle(i) + angleOffset;
                var x = Math.Cos(a) * orbitR;
                var y = Math.Sin(a) * orbitR;
                dots[i] = (cx + x, cy + y, y, baseRadius, 0.96, i);
            }
        }
        else if (t < t2)
        {
            // Transisi halus: Orbit Segitiga -> Garis Horizontal (Gelombang)
            var p = SmootherStep((t - t1) / DurTrans1To2);
            for (var i = 0; i < 3; i++)
            {
                var a = TriBaseAngle(i);
                var sx = Math.Cos(a) * orbitR;
                var sy = Math.Sin(a) * orbitR;
                var ex = (i - 1) * spacing;
                dots[i] = (cx + Lerp(sx, ex, p), cy + Lerp(sy, 0, p), 0, baseRadius, Lerp(0.96, 1.0, p), i);
            }
        }
        else if (t < t3)
        {
            // Fase 2: Gelombang 2x (ripple halus kiri -> tengah -> kanan)
            var p = (t - t2) / DurWave;
            var envelope = Math.Sin(Math.PI * p);
            var smoothEnv = Math.Pow(Math.Clamp(envelope, 0.0, 1.0), 0.55);
            for (var i = 0; i < 3; i++)
            {
                var phase = p * 4.0 * Math.PI - i * 0.85;
                var wave = Math.Sin(phase) * smoothEnv;
                var x = (i - 1) * spacing;
                var y = -wave * waveAmp;
                var scale = 1.0 + Math.Max(0.0, wave) * 0.14;
                dots[i] = (cx + x, cy + y, 0, baseRadius * scale, 1.0, i);
            }
        }
        else if (t < t4)
        {
            // Transisi halus: Garis Horizontal -> Formasi Komet
            var p = SmootherStep((t - t3) / DurTrans2To3);
            for (var i = 0; i < 3; i++)
            {
                var sx = (i - 1) * spacing;
                var a = CometBaseAngle(i);
                var ex = Math.Cos(a) * orbitR;
                var ey = Math.Sin(a) * orbitR;
                var scale = Lerp(1.0, CometScale(i), p);
                var op = Lerp(1.0, CometOpacity(i), p);
                dots[i] = (cx + Lerp(sx, ex, p), cy + Lerp(0, ey, p), 0, baseRadius * scale, op, i);
            }
        }
        else if (t < t5)
        {
            // Fase 3: Komet Mengorbit 2x putaran penuh dengan jarak antar-dot lebih lega + jejak halus
            var p = (t - t4) / DurComet;
            var angleOffset = EaseInOutBlend(p) * 4.0 * Math.PI;
            var trailEnv = Math.Sin(Math.PI * p);

            // Gambar jejak komet halus di belakang dot ekor (indeks 2) memakai PushOpacity
            if (trailEnv > 0.05)
            {
                var tailAngle = CometBaseAngle(2) + angleOffset;
                for (var step = 1; step <= 3; step++)
                {
                    var ta = tailAngle - step * 0.24;
                    var tx = cx + Math.Cos(ta) * orbitR;
                    var ty = cy + Math.Sin(ta) * orbitR;
                    var tr = baseRadius * (0.62 - step * 0.13);
                    var trailOpacity = Math.Clamp((0.36 - step * 0.09) * trailEnv, 0.0, 0.4);
                    if (trailOpacity > 0.005)
                    {
                        using (context.PushOpacity(trailOpacity))
                        {
                            context.DrawEllipse(TrailBrush, null, new Point(tx, ty), tr, tr);
                        }
                    }
                }
            }

            for (var i = 0; i < 3; i++)
            {
                var a = CometBaseAngle(i) + angleOffset;
                var x = Math.Cos(a) * orbitR;
                var y = Math.Sin(a) * orbitR;
                // Gambar kepala komet di lapisan paling depan (Z tertinggi)
                dots[i] = (cx + x, cy + y, 3 - i, baseRadius * CometScale(i), CometOpacity(i), i);
            }
        }
        else if (t < t6)
        {
            // Transisi halus: Formasi Komet -> Garis Horizontal (Breathing)
            var p = SmootherStep((t - t5) / DurTrans3To4);
            for (var i = 0; i < 3; i++)
            {
                var a = CometBaseAngle(i);
                var sx = Math.Cos(a) * orbitR;
                var sy = Math.Sin(a) * orbitR;
                var ex = (i - 1) * spacing;
                var scale = Lerp(CometScale(i), 1.0, p);
                var op = Lerp(CometOpacity(i), 1.0, p);
                dots[i] = (cx + Lerp(sx, ex, p), cy + Lerp(sy, 0, p), 0, baseRadius * scale, op, i);
            }
        }
        else if (t < t7)
        {
            // Fase 4: Breathing 2x (denyut tenang & serempak)
            var p = (t - t6) / DurBreathing;
            var breath = (1.0 - Math.Cos(p * 4.0 * Math.PI)) * 0.5;
            var curSpacing = spacing * (1.0 + breath * 0.14);
            var scale = 0.90 + breath * 0.28;
            var op = 0.72 + breath * 0.28;
            for (var i = 0; i < 3; i++)
            {
                var x = (i - 1) * curSpacing;
                dots[i] = (cx + x, cy, 0, baseRadius * scale, op, i);
            }
        }
        else if (t < t8)
        {
            // Jeda singkat sebelum Group Flip
            for (var i = 0; i < 3; i++)
            {
                var x = (i - 1) * spacing;
                dots[i] = (cx + x, cy, 0, baseRadius, 1.0, i);
            }
        }
        else if (t < t9)
        {
            // Fase 5: Group Flip 1x (2 setengah-putaran 180° sebagai satu kesatuan kaku mengelilingi sumbu vertikal)
            var p = (t - t8) / DurGroupFlip;
            var halfIndex = p < 0.5 ? 0 : 1;
            var halfProgress = (p - halfIndex * 0.5) * 2.0;
            var flipT = halfProgress < FlipPortion
                ? SmootherStep(halfProgress / FlipPortion)
                : 1.0;

            var theta = (halfIndex + flipT) * Math.PI;
            var cosTheta = Math.Cos(theta);
            var sinTheta = Math.Sin(theta);

            for (var i = 0; i < 3; i++)
            {
                double unitOffset = i - 1;
                var x = unitOffset * spacing * cosTheta;
                var z = unitOffset * sinTheta;
                var scale = 1.0 + z * 0.16;
                var op = z < 0 ? 1.0 + z * 0.34 : 1.0;
                dots[i] = (cx + x, cy, z, baseRadius * scale, Math.Clamp(op, 0.55, 1.0), i);
            }
        }
        else
        {
            // Transisi halus: Group Flip -> kembali ke posisi awal Orbit Segitiga
            var p = SmootherStep((t - t9) / DurTrans5To1);
            for (var i = 0; i < 3; i++)
            {
                var sx = (i - 1) * spacing;
                var a = TriBaseAngle(i);
                var ex = Math.Cos(a) * orbitR;
                var ey = Math.Sin(a) * orbitR;
                dots[i] = (cx + Lerp(sx, ex, p), cy + Lerp(0, ey, p), 0, baseRadius, Lerp(1.0, 0.96, p), i);
            }
        }

        // Urutkan Z dari belakang ke depan agar titik depan melintas rapi di atas titik belakang
        for (var a = 0; a < 2; a++)
        {
            for (var b = a + 1; b < 3; b++)
            {
                if (dots[b].Z < dots[a].Z)
                {
                    (dots[a], dots[b]) = (dots[b], dots[a]);
                }
            }
        }

        for (var i = 0; i < 3; i++)
        {
            var d = dots[i];
            var dotOpacity = Math.Clamp(d.Opacity, 0.15, 1.0);
            using (context.PushOpacity(dotOpacity))
            {
                context.DrawEllipse(DotBrushes[d.Index], null, new Point(d.X, d.Y), d.Radius, d.Radius);
            }
        }
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    // Gabungan linear + smootherstep ringan agar rotasi 2x putaran tetap berkecepatan konsisten namun start/stop lembut
    private static double EaseInOutBlend(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return Lerp(t, SmootherStep(t), 0.35);
    }

    // Quintic smootherstep (C2 continuous) agar percepatan & perlambatan halus tanpa hentakan
    private static double SmootherStep(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return t * t * t * (t * (t * 6.0 - 15.0) + 10.0);
    }
}
