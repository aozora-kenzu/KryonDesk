using System.Collections.Concurrent;
using System.Globalization;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Platform;

namespace KryonDesk.App.Controls;

// Kontrol vektor ringan untuk merender ikon SVG Hugeicons (outline) serta ikon brand (Claude & Gemini 4-warna) dari Assets/Icons/{IconName}.svg
public sealed class SvgIcon : Control
{
    private sealed class ParsedSvgIcon
    {
        public double ViewBoxWidth { get; init; } = 24.0;
        public double ViewBoxHeight { get; init; } = 24.0;
        public bool IsFilled { get; init; }
        public bool IsGeminiMultiColor { get; init; }
        public IBrush? BrandFillBrush { get; init; }
        public IReadOnlyList<Geometry> Geometries { get; init; } = [];
    }

    private static readonly ConcurrentDictionary<string, ParsedSvgIcon> IconCache =
        new(StringComparer.OrdinalIgnoreCase);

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

    public static readonly StyledProperty<string> IconNameProperty =
        AvaloniaProperty.Register<SvgIcon, string>(nameof(IconName), defaultValue: "chat");

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<SvgIcon>();

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<SvgIcon, double>(nameof(StrokeThickness), defaultValue: 1.65);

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

    static SvgIcon()
    {
        AffectsRender<SvgIcon>(IconNameProperty, ForegroundProperty, StrokeThicknessProperty);
        WidthProperty.OverrideDefaultValue<SvgIcon>(15);
        HeightProperty.OverrideDefaultValue<SvgIcon>(15);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (string.IsNullOrWhiteSpace(IconName) || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        var parsed = IconCache.GetOrAdd(IconName.Trim(), LoadIcon);
        if (parsed.Geometries.Count == 0)
        {
            return;
        }

        var vw = parsed.ViewBoxWidth > 0 ? parsed.ViewBoxWidth : 24.0;
        var vh = parsed.ViewBoxHeight > 0 ? parsed.ViewBoxHeight : 24.0;
        var scale = Math.Min(Bounds.Width / vw, Bounds.Height / vh);
        var offsetX = (Bounds.Width - vw * scale) / 2.0;
        var offsetY = (Bounds.Height - vh * scale) / 2.0;
        var matrix = Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offsetX, offsetY);

        using (context.PushTransform(matrix))
        {
            if (parsed.IsGeminiMultiColor)
            {
                var starGeo = parsed.Geometries[0];
                var rect = new Rect(0, 0, vw, vh);
                using (context.PushGeometryClip(starGeo))
                {
                    context.DrawRectangle(GeminiBlueBase, null, rect);
                    context.DrawRectangle(GeminiRedGlow, null, rect);
                    context.DrawRectangle(GeminiGreenGlow, null, rect);
                    context.DrawRectangle(GeminiYellowGlow, null, rect);
                }
                return;
            }

            if (parsed.IsFilled)
            {
                var fillBrush = parsed.BrandFillBrush ?? Foreground ?? Brushes.White;
                foreach (var geo in parsed.Geometries)
                {
                    context.DrawGeometry(fillBrush, null, geo);
                }
                return;
            }

            var brush = Foreground ?? Brushes.White;
            var pen = new Pen(brush, StrokeThickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            foreach (var geo in parsed.Geometries)
            {
                context.DrawGeometry(null, pen, geo);
            }
        }
    }

    private static ParsedSvgIcon LoadIcon(string iconName)
    {
        var list = new List<Geometry>();
        var uri = new Uri($"avares://KryonDesk/Assets/Icons/{iconName}.svg");
        double vw = 24.0;
        double vh = 24.0;
        bool isFilled = false;
        bool isGemini = iconName.Equals("gemini", StringComparison.OrdinalIgnoreCase);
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
                    var w = ParseDouble(parts[2]);
                    var h = ParseDouble(parts[3]);
                    if (w > 0 && h > 0)
                    {
                        vw = w;
                        vh = h;
                    }
                }
            }

            if (isGemini)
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
                        ViewBoxWidth = vw,
                        ViewBoxHeight = vh,
                        IsFilled = true,
                        IsGeminiMultiColor = true,
                        Geometries = list
                    };
                }
            }

            var rootFill = doc.Root.Attribute("fill")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(rootFill) &&
                !rootFill.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                isFilled = true;
                if (rootFill.StartsWith('#'))
                {
                    try { brandFill = SolidColorBrush.Parse(rootFill); } catch { }
                }
            }

            foreach (var el in doc.Root.Descendants())
            {
                var local = el.Name.LocalName;
                if (local.Equals("path", StringComparison.OrdinalIgnoreCase))
                {
                    var d = el.Attribute("d")?.Value;
                    if (!string.IsNullOrWhiteSpace(d) &&
                        !d.Replace(" ", "").Equals("M00h24v24H0z", StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(Geometry.Parse(d));
                    }
                }
                else if (local.Equals("circle", StringComparison.OrdinalIgnoreCase))
                {
                    var cx = ParseDouble(el.Attribute("cx")?.Value);
                    var cy = ParseDouble(el.Attribute("cy")?.Value);
                    var r = ParseDouble(el.Attribute("r")?.Value);
                    if (r > 0)
                    {
                        list.Add(new EllipseGeometry(new Rect(cx - r, cy - r, r * 2, r * 2)));
                    }
                }
                else if (local.Equals("ellipse", StringComparison.OrdinalIgnoreCase))
                {
                    var cx = ParseDouble(el.Attribute("cx")?.Value);
                    var cy = ParseDouble(el.Attribute("cy")?.Value);
                    var rx = ParseDouble(el.Attribute("rx")?.Value);
                    var ry = ParseDouble(el.Attribute("ry")?.Value);
                    if (rx > 0 && ry > 0)
                    {
                        list.Add(new EllipseGeometry(new Rect(cx - rx, cy - ry, rx * 2, ry * 2)));
                    }
                }
                else if (local.Equals("line", StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(new LineGeometry(
                        new Point(ParseDouble(el.Attribute("x1")?.Value), ParseDouble(el.Attribute("y1")?.Value)),
                        new Point(ParseDouble(el.Attribute("x2")?.Value), ParseDouble(el.Attribute("y2")?.Value))));
                }
                else if (local.Equals("rect", StringComparison.OrdinalIgnoreCase))
                {
                    var x = ParseDouble(el.Attribute("x")?.Value);
                    var y = ParseDouble(el.Attribute("y")?.Value);
                    var w = ParseDouble(el.Attribute("width")?.Value);
                    var h = ParseDouble(el.Attribute("height")?.Value);
                    if (w > 0 && h > 0)
                    {
                        list.Add(new RectangleGeometry(new Rect(x, y, w, h)));
                    }
                }
                else if (local.Equals("polyline", StringComparison.OrdinalIgnoreCase) ||
                         local.Equals("polygon", StringComparison.OrdinalIgnoreCase))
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
                            if (local.Equals("polygon", StringComparison.OrdinalIgnoreCase))
                            {
                                sb += " Z";
                            }
                            list.Add(Geometry.Parse(sb));
                        }
                    }
                }
            }
        }
        catch
        {
            // Kembalikan ikon kosong bila SVG gagal diparse
        }

        return new ParsedSvgIcon
        {
            ViewBoxWidth = vw,
            ViewBoxHeight = vh,
            IsFilled = isFilled,
            IsGeminiMultiColor = false,
            BrandFillBrush = brandFill,
            Geometries = list
        };
    }

    private static double ParseDouble(string? raw) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ? val : 0;
}
