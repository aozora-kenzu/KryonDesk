using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using KryonDesk.App.Services;
using KryonDesk.Core.Models;

namespace KryonDesk.App.Controls;

// Kontrol vektor ringan untuk merender ikon SVG Hugeicons (outline), ikon brand satu/multi-warna & gradasi (thesvg),
// serta ikon brand Claude & Gemini 4-warna dari Assets/Icons/{IconName}.svg
public sealed partial class SvgIcon : Control
{
    private sealed record SvgRenderLayer(
        Geometry Geometry,
        IBrush? Fill,
        bool FillUsesCurrentColor,
        IBrush? Stroke,
        bool StrokeUsesCurrentColor,
        double StrokeWidth,
        double Opacity,
        Matrix Transform,
        Geometry? ClipGeometry);

    private sealed class ParsedSvgIcon
    {
        public double ViewBoxX { get; init; }
        public double ViewBoxY { get; init; }
        public double ViewBoxWidth { get; init; } = 24.0;
        public double ViewBoxHeight { get; init; } = 24.0;
        public bool IsFilled { get; init; }
        public bool IsGeminiMultiColor { get; init; }
        public bool IsAntigravityMultiColor { get; init; }
        public bool IsRichMultiLayer { get; init; }
        public IBrush? BrandFillBrush { get; init; }
        public IReadOnlyList<Geometry> Geometries { get; init; } = [];
        public IReadOnlyList<SvgRenderLayer> Layers { get; init; } = [];
    }

    private static readonly ConcurrentDictionary<string, ParsedSvgIcon> IconCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly IBrush MonochromeNeutralBrush = new ImmutableSolidColorBrush(Color.Parse("#a1a1aa"));

    // Brush gradasi 4-warna resmi Gemini (biru #3689FF, merah #FA4340, kuning #F6C013, hijau #14BB69)
    private static readonly IBrush GeminiBlueBase = new SolidColorBrush(Color.Parse("#3689FF"));
    private static readonly IBrush GeminiRedGlow = new RadialGradientBrush
    {
        Center = new RelativePoint(0.36, 0.14, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.36, 0.14, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.62, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.58, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.FromArgb(245, 250, 67, 64), 0.0),
            new GradientStop(Color.FromArgb(140, 250, 67, 64), 0.45),
            new GradientStop(Color.FromArgb(0, 250, 67, 64), 1.0)
        ]
    };
    private static readonly IBrush GeminiYellowGlow = new RadialGradientBrush
    {
        Center = new RelativePoint(0.08, 0.50, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.08, 0.50, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.50, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.46, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.FromArgb(255, 246, 192, 19), 0.0),
            new GradientStop(Color.FromArgb(180, 246, 192, 19), 0.45),
            new GradientStop(Color.FromArgb(0, 246, 192, 19), 1.0)
        ]
    };
    private static readonly IBrush GeminiGreenGlow = new RadialGradientBrush
    {
        Center = new RelativePoint(0.36, 0.88, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.36, 0.88, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.62, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.58, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.FromArgb(245, 20, 187, 105), 0.0),
            new GradientStop(Color.FromArgb(145, 20, 187, 105), 0.45),
            new GradientStop(Color.FromArgb(0, 20, 187, 105), 1.0)
        ]
    };

    // Brush gradasi 4-warna resmi Google Antigravity (biru #3186FF, hijau #00B95C, kuning #FFE432, merah #FC413D)
    private static readonly IBrush AgyBlueBase = new SolidColorBrush(Color.Parse("#3186FF"));
    private static readonly IBrush AgyGreenGlow = new RadialGradientBrush
    {
        Center = new RelativePoint(0.08, 0.36, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.08, 0.36, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.55, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.52, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.FromArgb(250, 0, 185, 92), 0.0),
            new GradientStop(Color.FromArgb(165, 0, 185, 92), 0.48),
            new GradientStop(Color.FromArgb(0, 0, 185, 92), 1.0)
        ]
    };
    private static readonly IBrush AgyYellowGlow = new RadialGradientBrush
    {
        Center = new RelativePoint(0.36, 0.08, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.36, 0.08, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.52, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.45, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.FromArgb(255, 255, 228, 50), 0.0),
            new GradientStop(Color.FromArgb(180, 251, 188, 4), 0.46),
            new GradientStop(Color.FromArgb(0, 251, 188, 4), 1.0)
        ]
    };
    private static readonly IBrush AgyRedGlow = new RadialGradientBrush
    {
        Center = new RelativePoint(0.86, 0.24, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.86, 0.24, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.56, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.54, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.FromArgb(250, 252, 65, 61), 0.0),
            new GradientStop(Color.FromArgb(155, 252, 65, 61), 0.46),
            new GradientStop(Color.FromArgb(0, 252, 65, 61), 1.0)
        ]
    };
    private static readonly IBrush AgyPeriwinkleGlow = new RadialGradientBrush
    {
        Center = new RelativePoint(0.90, 0.56, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.90, 0.56, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.44, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.44, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.FromArgb(170, 116, 155, 255), 0.0),
            new GradientStop(Color.FromArgb(0, 116, 155, 255), 1.0)
        ]
    };

    public static readonly StyledProperty<string> IconNameProperty =
        AvaloniaProperty.Register<SvgIcon, string>(nameof(IconName), defaultValue: "chat");

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<SvgIcon>();

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<SvgIcon, double>(nameof(StrokeThickness), defaultValue: 1.65);

    public static readonly StyledProperty<bool> PreserveExplicitColorProperty =
        AvaloniaProperty.Register<SvgIcon, bool>(nameof(PreserveExplicitColor), defaultValue: false);

    public string IconName
    {
        get => GetValue(IconNameProperty);
        set => SetValue(IconNameProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public bool PreserveExplicitColor
    {
        get => GetValue(PreserveExplicitColorProperty);
        set => SetValue(PreserveExplicitColorProperty, value);
    }

    static SvgIcon()
    {
        AffectsRender<SvgIcon>(IconNameProperty, ForegroundProperty, StrokeThicknessProperty, PreserveExplicitColorProperty);
        WidthProperty.OverrideDefaultValue<SvgIcon>(15);
        HeightProperty.OverrideDefaultValue<SvgIcon>(15);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AppIconThemeManager.ModeChanged += OnIconColorModeChanged;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        AppIconThemeManager.ModeChanged -= OnIconColorModeChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnIconColorModeChanged(IconColorMode _) => InvalidateVisual();

    private IBrush ResolveOutlineBrush()
    {
        if (PreserveExplicitColor)
        {
            return Foreground ?? Brushes.White;
        }

        // Pertahankan ikon putih eksplisit di atas tombol solid (Send, Stop, PrimaryBtn) agar kontras tetap tinggi
        if (IsSet(ForegroundProperty) &&
            Foreground is ISolidColorBrush solid &&
            solid.Color.A >= 240 &&
            solid.Color.R >= 250 &&
            solid.Color.G >= 250 &&
            solid.Color.B >= 250)
        {
            return Foreground;
        }

        if (!AppIconThemeManager.IsColorfulEnabled)
        {
            if (Foreground is ISolidColorBrush fgSolid)
            {
                var maxC = Math.Max(fgSolid.Color.R, Math.Max(fgSolid.Color.G, fgSolid.Color.B));
                var minC = Math.Min(fgSolid.Color.R, Math.Min(fgSolid.Color.G, fgSolid.Color.B));
                // Pertahankan abu-abu/putih netral; netralkan warna aksen menjadi monokrom bersih
                if (maxC - minC <= 24)
                {
                    return Foreground;
                }
                return MonochromeNeutralBrush;
            }
            return Foreground ?? MonochromeNeutralBrush;
        }

        return AppIconThemeManager.ResolveSemanticBrush(IconName) ?? Foreground ?? Brushes.White;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (string.IsNullOrWhiteSpace(IconName) || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        var parsed = IconCache.GetOrAdd(IconName.Trim(), LoadIcon);
        if (parsed.Geometries.Count == 0 && parsed.Layers.Count == 0)
        {
            return;
        }

        var vw = parsed.ViewBoxWidth > 0 ? parsed.ViewBoxWidth : 24.0;
        var vh = parsed.ViewBoxHeight > 0 ? parsed.ViewBoxHeight : 24.0;
        var scale = Math.Min(Bounds.Width / vw, Bounds.Height / vh);
        var offsetX = (Bounds.Width - vw * scale) / 2.0;
        var offsetY = (Bounds.Height - vh * scale) / 2.0;
        var matrix = Matrix.CreateTranslation(-parsed.ViewBoxX, -parsed.ViewBoxY)
                     * Matrix.CreateScale(scale, scale)
                     * Matrix.CreateTranslation(offsetX, offsetY);

        using (context.PushTransform(matrix))
        {
            if (parsed.IsGeminiMultiColor && parsed.Geometries.Count > 0)
            {
                var starGeo = parsed.Geometries[0];
                var rect = new Rect(parsed.ViewBoxX, parsed.ViewBoxY, vw, vh);
                using (context.PushGeometryClip(starGeo))
                {
                    context.DrawRectangle(GeminiBlueBase, null, rect);
                    context.DrawRectangle(GeminiRedGlow, null, rect);
                    context.DrawRectangle(GeminiGreenGlow, null, rect);
                    context.DrawRectangle(GeminiYellowGlow, null, rect);
                }
                return;
            }

            if (parsed.IsAntigravityMultiColor && parsed.Geometries.Count > 0)
            {
                var archGeo = parsed.Geometries[0];
                var rect = new Rect(parsed.ViewBoxX, parsed.ViewBoxY, vw, vh);
                using (context.PushGeometryClip(archGeo))
                {
                    context.DrawRectangle(AgyBlueBase, null, rect);
                    context.DrawRectangle(AgyGreenGlow, null, rect);
                    context.DrawRectangle(AgyRedGlow, null, rect);
                    context.DrawRectangle(AgyYellowGlow, null, rect);
                    context.DrawRectangle(AgyPeriwinkleGlow, null, rect);
                }
                return;
            }

            if (parsed.IsRichMultiLayer && parsed.Layers.Count > 0)
            {
                var fallbackFg = Foreground ?? Brushes.White;
                foreach (var layer in parsed.Layers)
                {
                    var fill = layer.FillUsesCurrentColor ? fallbackFg : layer.Fill;
                    var strokeBrush = layer.StrokeUsesCurrentColor ? fallbackFg : layer.Stroke;
                    var pen = strokeBrush is not null
                        ? new Pen(strokeBrush, layer.StrokeWidth > 0 ? layer.StrokeWidth : StrokeThickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round)
                        : null;

                    if (fill is null && pen is null) continue;

                    using var clipState = layer.ClipGeometry is not null
                        ? context.PushGeometryClip(layer.ClipGeometry)
                        : default(DrawingContext.PushedState);
                    using var opState = layer.Opacity < 0.999
                        ? context.PushOpacity(Math.Clamp(layer.Opacity, 0.0, 1.0))
                        : default(DrawingContext.PushedState);
                    using var txState = !layer.Transform.IsIdentity
                        ? context.PushTransform(layer.Transform)
                        : default(DrawingContext.PushedState);

                    context.DrawGeometry(fill, pen, layer.Geometry);
                }
                return;
            }

            if (parsed.IsFilled)
            {
                var fillBrush = parsed.BrandFillBrush ?? ResolveOutlineBrush();
                foreach (var geo in parsed.Geometries)
                {
                    context.DrawGeometry(fillBrush, null, geo);
                }
                return;
            }

            var brush = ResolveOutlineBrush();
            var outlinePen = new Pen(brush, StrokeThickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            foreach (var geo in parsed.Geometries)
            {
                context.DrawGeometry(null, outlinePen, geo);
            }
        }
    }

    private static ParsedSvgIcon LoadIcon(string iconName)
    {
        var list = new List<Geometry>();
        var layers = new List<SvgRenderLayer>();
        var uri = new Uri($"avares://KryonDesk/Assets/Icons/{iconName}.svg");
        double vx = 0.0;
        double vy = 0.0;
        double vw = 24.0;
        double vh = 24.0;
        bool isFilled = false;
        bool isGemini = iconName.Equals("gemini", StringComparison.OrdinalIgnoreCase);
        bool isAntigravity = iconName.Equals("antigravity", StringComparison.OrdinalIgnoreCase);
        bool hasRichColorsOrTransforms = false;
        IBrush? brandFill = null;

        try
        {
            if (!AssetLoader.Exists(uri))
            {
                return new ParsedSvgIcon();
            }

            using var stream = AssetLoader.Open(uri);
            var doc = XDocument.Load(stream);
            if (doc.Root is null)
            {
                return new ParsedSvgIcon();
            }

            var viewBox = doc.Root.Attribute("viewBox")?.Value;
            if (!string.IsNullOrWhiteSpace(viewBox))
            {
                var parts = viewBox.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 4)
                {
                    var x = ParseDouble(parts[0]);
                    var y = ParseDouble(parts[1]);
                    var w = ParseDouble(parts[2]);
                    var h = ParseDouble(parts[3]);
                    if (w > 0 && h > 0)
                    {
                        vx = x;
                        vy = y;
                        vw = w;
                        vh = h;
                    }
                }
            }
            else
            {
                var w = ParseDouble(doc.Root.Attribute("width")?.Value);
                var h = ParseDouble(doc.Root.Attribute("height")?.Value);
                if (w > 0 && h > 0)
                {
                    vw = w;
                    vh = h;
                }
            }

            if (isGemini || isAntigravity)
            {
                var maskPath = doc.Root.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName.Equals("mask", StringComparison.OrdinalIgnoreCase))
                    ?.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName.Equals("path", StringComparison.OrdinalIgnoreCase))
                    ?.Attribute("d")?.Value;

                if (!string.IsNullOrWhiteSpace(maskPath))
                {
                    list.Add(Geometry.Parse(maskPath));
                    return new ParsedSvgIcon
                    {
                        ViewBoxX = vx,
                        ViewBoxY = vy,
                        ViewBoxWidth = vw,
                        ViewBoxHeight = vh,
                        IsFilled = true,
                        IsGeminiMultiColor = isGemini,
                        IsAntigravityMultiColor = isAntigravity,
                        Geometries = list
                    };
                }
            }

            var gradients = ParseGradients(doc.Root);
            var masks = ParseMasks(doc.Root);

            var isConnectorBrand = iconName.StartsWith("connector-", StringComparison.OrdinalIgnoreCase);
            hasRichColorsOrTransforms = isConnectorBrand;

            var rootFillRaw = GetStyleOrAttr(doc.Root, "fill");
            if (!string.IsNullOrWhiteSpace(rootFillRaw) &&
                !rootFillRaw.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                isFilled = true;
                if (!rootFillRaw.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
                {
                    brandFill = ResolveBrush(rootFillRaw, gradients, out _);
                }
            }

            WalkElements(
                doc.Root,
                gradients,
                masks,
                Matrix.Identity,
                1.0,
                inheritedFillRaw: rootFillRaw,
                inheritedStrokeRaw: GetStyleOrAttr(doc.Root, "stroke"),
                inheritedClip: null,
                list,
                layers,
                ref hasRichColorsOrTransforms);
        }
        catch
        {
            // Kembalikan ikon kosong bila SVG gagal diparse
        }

        return new ParsedSvgIcon
        {
            ViewBoxX = vx,
            ViewBoxY = vy,
            ViewBoxWidth = vw,
            ViewBoxHeight = vh,
            IsFilled = isFilled,
            IsGeminiMultiColor = false,
            IsRichMultiLayer = hasRichColorsOrTransforms && layers.Count > 0,
            BrandFillBrush = brandFill,
            Geometries = list,
            Layers = layers
        };
    }

    private static void WalkElements(
        XElement parent,
        Dictionary<string, IBrush> gradients,
        Dictionary<string, Geometry> masks,
        Matrix inheritedTransform,
        double inheritedOpacity,
        string? inheritedFillRaw,
        string? inheritedStrokeRaw,
        Geometry? inheritedClip,
        List<Geometry> flatGeometries,
        List<SvgRenderLayer> layers,
        ref bool hasRichColorsOrTransforms)
    {
        foreach (var el in parent.Elements())
        {
            var local = el.Name.LocalName.ToLowerInvariant();
            if (local is "defs" or "mask" or "clippath" or "filter" or "title" or "desc" or "metadata" or "style" or "script")
            {
                continue;
            }

            var localTx = ParseTransform(el.Attribute("transform")?.Value);
            if (!localTx.IsIdentity)
            {
                hasRichColorsOrTransforms = true;
            }
            var combinedTx = localTx * inheritedTransform;

            var opacity = inheritedOpacity * ParseDouble(GetStyleOrAttr(el, "opacity"), 1.0);
            var fillRaw = GetStyleOrAttr(el, "fill") ?? inheritedFillRaw;
            var strokeRaw = GetStyleOrAttr(el, "stroke") ?? inheritedStrokeRaw;

            var clip = inheritedClip;
            var maskRef = ExtractUrlRef(el.Attribute("mask")?.Value) ?? ExtractUrlRef(el.Attribute("clip-path")?.Value);
            if (!string.IsNullOrWhiteSpace(maskRef) && masks.TryGetValue(maskRef, out var maskGeo))
            {
                clip = maskGeo;
                hasRichColorsOrTransforms = true;
            }

            if (local == "g")
            {
                WalkElements(el, gradients, masks, combinedTx, opacity, fillRaw, strokeRaw, clip, flatGeometries, layers, ref hasRichColorsOrTransforms);
                continue;
            }

            var geo = BuildGeometry(el, local);
            if (geo is null) continue;

            flatGeometries.Add(geo);

            var fillOpacity = ParseDouble(GetStyleOrAttr(el, "fill-opacity"), 1.0);
            var strokeOpacity = ParseDouble(GetStyleOrAttr(el, "stroke-opacity"), 1.0);
            var strokeWidth = ParseDouble(GetStyleOrAttr(el, "stroke-width"), 0.0);

            var fillBrush = ResolveBrush(fillRaw, gradients, out var fillCurrent);
            var strokeBrush = ResolveBrush(strokeRaw, gradients, out var strokeCurrent);

            // Hanya aktifkan mode multi-layer warna bila ada fill warna/gradasi eksplisit
            // (jangan aktifkan hanya karena stroke="#141B34" bawaan Hugeicons outline agar tetap mengikuti Foreground)
            if (fillBrush is not null)
            {
                hasRichColorsOrTransforms = true;
            }

            var layerOpacity = opacity * (fillBrush is not null || fillCurrent ? fillOpacity : strokeOpacity);
            layers.Add(new SvgRenderLayer(
                geo,
                fillBrush,
                fillCurrent,
                strokeBrush,
                strokeCurrent,
                strokeWidth,
                layerOpacity,
                combinedTx,
                clip));
        }
    }

    private static Dictionary<string, Geometry> ParseMasks(XElement root)
    {
        var map = new Dictionary<string, Geometry>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in root.Descendants())
        {
            var local = el.Name.LocalName.ToLowerInvariant();
            if (local is not ("mask" or "clippath")) continue;
            var id = el.Attribute("id")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(id)) continue;

            foreach (var child in el.Descendants())
            {
                var geo = BuildGeometry(child, child.Name.LocalName.ToLowerInvariant());
                if (geo is not null)
                {
                    map[id] = geo;
                    break;
                }
            }
        }
        return map;
    }

    private static Dictionary<string, IBrush> ParseGradients(XElement root)
    {
        var map = new Dictionary<string, IBrush>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in root.Descendants())
        {
            var local = el.Name.LocalName.ToLowerInvariant();
            if (local is not ("lineargradient" or "radialgradient")) continue;
            var id = el.Attribute("id")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(id)) continue;

            var stops = new GradientStops();
            foreach (var stopEl in el.Elements().Where(e => e.Name.LocalName.Equals("stop", StringComparison.OrdinalIgnoreCase)))
            {
                var colorRaw = GetStyleOrAttr(stopEl, "stop-color");
                if (string.IsNullOrWhiteSpace(colorRaw)) continue;
                if (!TryParseColor(colorRaw, out var color)) continue;

                var stopOpacity = ParseDouble(GetStyleOrAttr(stopEl, "stop-opacity"), 1.0);
                if (stopOpacity < 0.999)
                {
                    color = Color.FromArgb((byte)Math.Clamp(Math.Round(color.A * stopOpacity), 0, 255), color.R, color.G, color.B);
                }

                var offset = ParseOffset(stopEl.Attribute("offset")?.Value);
                stops.Add(new GradientStop(color, offset));
            }

            if (stops.Count == 0) continue;

            var userSpace = string.Equals(el.Attribute("gradientUnits")?.Value, "userSpaceOnUse", StringComparison.OrdinalIgnoreCase);
            var tx = ParseTransform(el.Attribute("gradientTransform")?.Value);

            if (local == "lineargradient")
            {
                var x1 = ParseDouble(el.Attribute("x1")?.Value, 0.0);
                var y1 = ParseDouble(el.Attribute("y1")?.Value, 0.0);
                var x2 = ParseDouble(el.Attribute("x2")?.Value, userSpace ? 0.0 : 1.0);
                var y2 = ParseDouble(el.Attribute("y2")?.Value, 0.0);

                if (userSpace)
                {
                    var p1 = new Point(x1, y1) * tx;
                    var p2 = new Point(x2, y2) * tx;
                    map[id] = new LinearGradientBrush
                    {
                        StartPoint = new RelativePoint(p1.X, p1.Y, RelativeUnit.Absolute),
                        EndPoint = new RelativePoint(p2.X, p2.Y, RelativeUnit.Absolute),
                        GradientStops = stops
                    };
                }
                else
                {
                    map[id] = new LinearGradientBrush
                    {
                        StartPoint = new RelativePoint(x1, y1, RelativeUnit.Relative),
                        EndPoint = new RelativePoint(x2, y2, RelativeUnit.Relative),
                        GradientStops = stops
                    };
                }
            }
            else
            {
                var cx = ParseDouble(el.Attribute("cx")?.Value, userSpace ? 0.0 : 0.5);
                var cy = ParseDouble(el.Attribute("cy")?.Value, userSpace ? 0.0 : 0.5);
                var fx = ParseDouble(el.Attribute("fx")?.Value, cx);
                var fy = ParseDouble(el.Attribute("fy")?.Value, cy);
                var r = ParseDouble(el.Attribute("r")?.Value, userSpace ? 1.0 : 0.5);

                if (userSpace)
                {
                    var c = new Point(cx, cy) * tx;
                    var f = new Point(fx, fy) * tx;
                    var rx = Math.Max(0.01, r * Math.Sqrt(tx.M11 * tx.M11 + tx.M12 * tx.M12));
                    var ry = Math.Max(0.01, r * Math.Sqrt(tx.M21 * tx.M21 + tx.M22 * tx.M22));
                    map[id] = new RadialGradientBrush
                    {
                        Center = new RelativePoint(c.X, c.Y, RelativeUnit.Absolute),
                        GradientOrigin = new RelativePoint(f.X, f.Y, RelativeUnit.Absolute),
                        RadiusX = new RelativeScalar(rx, RelativeUnit.Absolute),
                        RadiusY = new RelativeScalar(ry, RelativeUnit.Absolute),
                        GradientStops = stops
                    };
                }
                else
                {
                    map[id] = new RadialGradientBrush
                    {
                        Center = new RelativePoint(cx, cy, RelativeUnit.Relative),
                        GradientOrigin = new RelativePoint(fx, fy, RelativeUnit.Relative),
                        RadiusX = new RelativeScalar(Math.Max(0.01, r), RelativeUnit.Relative),
                        RadiusY = new RelativeScalar(Math.Max(0.01, r), RelativeUnit.Relative),
                        GradientStops = stops
                    };
                }
            }
        }
        return map;
    }

    private static Geometry? BuildGeometry(XElement el, string local)
    {
        try
        {
            if (local == "path")
            {
                var d = el.Attribute("d")?.Value;
                if (!string.IsNullOrWhiteSpace(d) &&
                    !d.Replace(" ", "").Equals("M00h24v24H0z", StringComparison.OrdinalIgnoreCase))
                {
                    return Geometry.Parse(d);
                }
                return null;
            }
            if (local == "circle")
            {
                var cx = ParseDouble(el.Attribute("cx")?.Value);
                var cy = ParseDouble(el.Attribute("cy")?.Value);
                var r = ParseDouble(el.Attribute("r")?.Value);
                return r > 0 ? new EllipseGeometry(new Rect(cx - r, cy - r, r * 2, r * 2)) : null;
            }
            if (local == "ellipse")
            {
                var cx = ParseDouble(el.Attribute("cx")?.Value);
                var cy = ParseDouble(el.Attribute("cy")?.Value);
                var rx = ParseDouble(el.Attribute("rx")?.Value);
                var ry = ParseDouble(el.Attribute("ry")?.Value);
                return rx > 0 && ry > 0 ? new EllipseGeometry(new Rect(cx - rx, cy - ry, rx * 2, ry * 2)) : null;
            }
            if (local == "line")
            {
                return new LineGeometry(
                    new Point(ParseDouble(el.Attribute("x1")?.Value), ParseDouble(el.Attribute("y1")?.Value)),
                    new Point(ParseDouble(el.Attribute("x2")?.Value), ParseDouble(el.Attribute("y2")?.Value)));
            }
            if (local == "rect")
            {
                var x = ParseDouble(el.Attribute("x")?.Value);
                var y = ParseDouble(el.Attribute("y")?.Value);
                var w = ParseDouble(el.Attribute("width")?.Value);
                var h = ParseDouble(el.Attribute("height")?.Value);
                var rx = ParseDouble(el.Attribute("rx")?.Value);
                var ry = ParseDouble(el.Attribute("ry")?.Value, rx);
                return w > 0 && h > 0 ? new RectangleGeometry(new Rect(x, y, w, h), rx, ry) : null;
            }
            if (local is "polyline" or "polygon")
            {
                var pts = el.Attribute("points")?.Value;
                if (!string.IsNullOrWhiteSpace(pts))
                {
                    var coords = pts.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
                    if (coords.Length >= 4)
                    {
                        var sb = $"M {coords[0]},{coords[1]}";
                        for (var i = 2; i + 1 < coords.Length; i += 2)
                        {
                            sb += $" L {coords[i]},{coords[i + 1]}";
                        }
                        if (local == "polygon")
                        {
                            sb += " Z";
                        }
                        return Geometry.Parse(sb);
                    }
                }
            }
        }
        catch { }

        return null;
    }

    private static IBrush? ResolveBrush(string? raw, Dictionary<string, IBrush> gradients, out bool usesCurrentColor)
    {
        usesCurrentColor = false;
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var trimmed = raw.Trim();
        if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("transparent", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (trimmed.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
        {
            usesCurrentColor = true;
            return null;
        }

        var urlId = ExtractUrlRef(trimmed);
        if (!string.IsNullOrWhiteSpace(urlId))
        {
            return gradients.TryGetValue(urlId, out var grad) ? grad : null;
        }

        return TryParseColor(trimmed, out var color) ? new SolidColorBrush(color) : null;
    }

    private static bool TryParseColor(string raw, out Color color)
    {
        try
        {
            color = Color.Parse(raw.Trim());
            return true;
        }
        catch
        {
            color = default;
            return false;
        }
    }

    private static string? GetStyleOrAttr(XElement el, string propName)
    {
        var style = el.Attribute("style")?.Value;
        if (!string.IsNullOrWhiteSpace(style))
        {
            foreach (var decl in style.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var colon = decl.IndexOf(':');
                if (colon <= 0) continue;
                var key = decl[..colon].Trim();
                if (key.Equals(propName, StringComparison.OrdinalIgnoreCase))
                {
                    return decl[(colon + 1)..].Trim();
                }
            }
        }

        return el.Attribute(propName)?.Value?.Trim();
    }

    private static string? ExtractUrlRef(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = UrlRefRegex().Match(raw);
        return m.Success ? m.Groups["id"].Value.Trim() : null;
    }

    private static Matrix ParseTransform(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Matrix.Identity;
        var result = Matrix.Identity;
        foreach (Match m in TransformCallRegex().Matches(raw))
        {
            var fn = m.Groups["fn"].Value.Trim().ToLowerInvariant();
            var args = m.Groups["args"].Value
                .Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries)
                .Select(a => ParseDouble(a))
                .ToArray();

            Matrix step = Matrix.Identity;
            switch (fn)
            {
                case "translate" when args.Length >= 1:
                    step = Matrix.CreateTranslation(args[0], args.Length >= 2 ? args[1] : 0.0);
                    break;
                case "scale" when args.Length >= 1:
                    step = Matrix.CreateScale(args[0], args.Length >= 2 ? args[1] : args[0]);
                    break;
                case "rotate" when args.Length >= 1:
                {
                    var rad = args[0] * Math.PI / 180.0;
                    if (args.Length >= 3)
                    {
                        step = Matrix.CreateTranslation(-args[1], -args[2])
                               * Matrix.CreateRotation(rad)
                               * Matrix.CreateTranslation(args[1], args[2]);
                    }
                    else
                    {
                        step = Matrix.CreateRotation(rad);
                    }
                    break;
                }
                case "matrix" when args.Length >= 6:
                    step = new Matrix(args[0], args[1], args[2], args[3], args[4], args[5]);
                    break;
            }

            result = step * result;
        }
        return result;
    }

    private static double ParseOffset(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0.0;
        var trimmed = raw.Trim();
        if (trimmed.EndsWith('%'))
        {
            return Math.Clamp(ParseDouble(trimmed[..^1]) / 100.0, 0.0, 1.0);
        }
        return Math.Clamp(ParseDouble(trimmed), 0.0, 1.0);
    }

    private static double ParseDouble(string? raw, double fallback = 0.0)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var clean = raw.Trim().Replace("px", "", StringComparison.OrdinalIgnoreCase).Trim();
        return double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ? val : fallback;
    }

    [GeneratedRegex(@"url\(\s*['""]?#(?<id>[^)'""]+)['""]?\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRefRegex();

    [GeneratedRegex(@"(?<fn>matrix|translate|scale|rotate)\s*\((?<args>[^)]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex TransformCallRegex();
}
