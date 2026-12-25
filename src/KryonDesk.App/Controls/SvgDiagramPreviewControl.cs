using System.Globalization;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using KryonDesk.App.Services;

namespace KryonDesk.App.Controls;

// Kontrol vektor native ringan untuk merender pratinjau SVG & diagram Mermaid langsung di chat tanpa WebView
public sealed class SvgDiagramPreviewControl : Control
{
    private abstract record RenderPrimitive;

    private sealed record GeometryPrimitive(
        Geometry Geometry,
        IBrush? Fill,
        Pen? Stroke,
        double Opacity,
        Matrix Transform) : RenderPrimitive;

    private sealed record TextPrimitive(
        string Text,
        double X,
        double Y,
        double FontSize,
        FontWeight Weight,
        IBrush Fill,
        string TextAnchor,
        double Opacity,
        Matrix Transform) : RenderPrimitive;

    private sealed class ParsedDiagram
    {
        public double ViewBoxX { get; init; }
        public double ViewBoxY { get; init; }
        public double ViewBoxW { get; init; } = 400;
        public double ViewBoxH { get; init; } = 200;
        public List<RenderPrimitive> Primitives { get; } = [];
    }

    public static readonly StyledProperty<string> SvgMarkupProperty =
        AvaloniaProperty.Register<SvgDiagramPreviewControl, string>(nameof(SvgMarkup), defaultValue: string.Empty);

    public string SvgMarkup
    {
        get => GetValue(SvgMarkupProperty);
        set => SetValue(SvgMarkupProperty, value);
    }

    private ParsedDiagram? _parsed;
    private string _lastMarkup = string.Empty;
    private bool _fontSubscribed;

    static SvgDiagramPreviewControl()
    {
        SvgMarkupProperty.Changed.AddClassHandler<SvgDiagramPreviewControl>((ctrl, _) =>
        {
            ctrl.RebuildDiagram();
            ctrl.InvalidateMeasure();
            ctrl.InvalidateVisual();
        });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_fontSubscribed)
        {
            AppFontManager.FontChanged += OnAppFontChanged;
            _fontSubscribed = true;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_fontSubscribed)
        {
            AppFontManager.FontChanged -= OnAppFontChanged;
            _fontSubscribed = false;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAppFontChanged(FontFamily _)
    {
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        EnsureParsed();
        if (_parsed is null || _parsed.ViewBoxW <= 0 || _parsed.ViewBoxH <= 0)
        {
            return new Size(320, 140);
        }

        var maxW = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? Math.Min(680, _parsed.ViewBoxW)
            : Math.Min(availableSize.Width, Math.Max(320, _parsed.ViewBoxW));

        var aspect = _parsed.ViewBoxH / _parsed.ViewBoxW;
        var desiredH = Math.Clamp(maxW * aspect, 110, 440);
        return new Size(maxW, desiredH);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        EnsureParsed();
        if (_parsed is null || Bounds.Width <= 0 || Bounds.Height <= 0 || _parsed.ViewBoxW <= 0 || _parsed.ViewBoxH <= 0)
        {
            return;
        }

        var pad = 8.0;
        var availW = Math.Max(1, Bounds.Width - pad * 2);
        var availH = Math.Max(1, Bounds.Height - pad * 2);
        var scale = Math.Min(availW / _parsed.ViewBoxW, availH / _parsed.ViewBoxH);
        var offsetX = (Bounds.Width - _parsed.ViewBoxW * scale) / 2.0 - _parsed.ViewBoxX * scale;
        var offsetY = (Bounds.Height - _parsed.ViewBoxH * scale) / 2.0 - _parsed.ViewBoxY * scale;

        var rootMatrix = Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offsetX, offsetY);
        var uiFont = AppFontManager.CurrentFontFamily;

        using (context.PushTransform(rootMatrix))
        {
            foreach (var prim in _parsed.Primitives)
            {
                using var opScope = prim switch
                {
                    GeometryPrimitive gp when gp.Opacity < 0.999 => context.PushOpacity(gp.Opacity),
                    TextPrimitive tp when tp.Opacity < 0.999 => context.PushOpacity(tp.Opacity),
                    _ => default(DrawingContext.PushedState)
                };

                switch (prim)
                {
                    case GeometryPrimitive gp:
                        if (!gp.Transform.IsIdentity)
                        {
                            using (context.PushTransform(gp.Transform))
                            {
                                context.DrawGeometry(gp.Fill, gp.Stroke, gp.Geometry);
                            }
                        }
                        else
                        {
                            context.DrawGeometry(gp.Fill, gp.Stroke, gp.Geometry);
                        }
                        break;

                    case TextPrimitive tp:
                        var typeface = new Typeface(uiFont, FontStyle.Normal, tp.Weight);
                        var formatted = new FormattedText(
                            tp.Text,
                            CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight,
                            typeface,
                            Math.Max(6, tp.FontSize),
                            tp.Fill);

                        var drawX = tp.TextAnchor switch
                        {
                            "middle" => tp.X - formatted.Width / 2.0,
                            "end" => tp.X - formatted.Width,
                            _ => tp.X
                        };
                        var drawY = tp.Y - formatted.Baseline;

                        if (!tp.Transform.IsIdentity)
                        {
                            using (context.PushTransform(tp.Transform))
                            {
                                context.DrawText(formatted, new Point(drawX, drawY));
                            }
                        }
                        else
                        {
                            context.DrawText(formatted, new Point(drawX, drawY));
                        }
                        break;
                }
            }
        }
    }

    private void EnsureParsed()
    {
        if (!string.Equals(_lastMarkup, SvgMarkup, StringComparison.Ordinal))
        {
            RebuildDiagram();
        }
    }

    private void RebuildDiagram()
    {
        _lastMarkup = SvgMarkup ?? string.Empty;
        _parsed = null;
        if (string.IsNullOrWhiteSpace(_lastMarkup)) return;

        try
        {
            var doc = XDocument.Parse(_lastMarkup);
            var root = doc.Root;
            if (root is null) return;

            var (vx, vy, vw, vh) = ParseViewBox(root);
            var diagram = new ParsedDiagram { ViewBoxX = vx, ViewBoxY = vy, ViewBoxW = vw, ViewBoxH = vh };
            ParseChildren(root, diagram, Matrix.Identity, 1.0, inheritedFill: null, inheritedStroke: null);
            _parsed = diagram;
        }
        catch
        {
            _parsed = null;
        }
    }

    private static void ParseChildren(
        XElement parent,
        ParsedDiagram diagram,
        Matrix currentTransform,
        double currentOpacity,
        IBrush? inheritedFill,
        IBrush? inheritedStroke)
    {
        foreach (var el in parent.Elements())
        {
            var local = el.Name.LocalName.ToLowerInvariant();
            if (local is "defs" or "style" or "title" or "desc" or "metadata" or "script")
            {
                continue;
            }

            var elTransform = ParseTransform(el.Attribute("transform")?.Value) * currentTransform;
            var elOpacity = currentOpacity * ParseDouble(el.Attribute("opacity")?.Value, 1.0);

            var fillAttr = el.Attribute("fill")?.Value;
            var strokeAttr = el.Attribute("stroke")?.Value;
            var fill = fillAttr is not null ? ParseBrush(fillAttr) : inheritedFill;
            var strokeBrush = strokeAttr is not null ? ParseBrush(strokeAttr) : inheritedStroke;

            if (local == "g")
            {
                ParseChildren(el, diagram, elTransform, elOpacity, fill, strokeBrush);
                continue;
            }

            if (local == "text")
            {
                var content = el.Value;
                if (string.IsNullOrWhiteSpace(content)) continue;
                var x = ParseDouble(el.Attribute("x")?.Value, 0);
                var y = ParseDouble(el.Attribute("y")?.Value, 0);
                var fs = ParseDouble(el.Attribute("font-size")?.Value, 12);
                var fw = ParseFontWeight(el.Attribute("font-weight")?.Value);
                var anchor = (el.Attribute("text-anchor")?.Value ?? "start").Trim().ToLowerInvariant();
                var textBrush = fill ?? new SolidColorBrush(Color.Parse("#e5e7eb"));
                diagram.Primitives.Add(new TextPrimitive(content, x, y, fs, fw, textBrush, anchor, elOpacity, elTransform));
                continue;
            }

            var geo = BuildGeometry(el, local);
            if (geo is null) continue;

            // Default SVG fill untuk bentuk dasar adalah hitam (pada tema gelap kita pakai abu terang bila tidak disetel)
            var effectiveFill = fillAttr is null && inheritedFill is null
                ? (local is "line" or "polyline" ? null : new SolidColorBrush(Color.Parse("#e5e7eb")))
                : fill;

            Pen? pen = null;
            if (strokeBrush is not null)
            {
                var sw = ParseDouble(el.Attribute("stroke-width")?.Value, 1.5);
                var dash = ParseDashArray(el.Attribute("stroke-dasharray")?.Value);
                pen = new Pen(strokeBrush, sw, dashStyle: dash, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            }

            if (effectiveFill is not null || pen is not null)
            {
                diagram.Primitives.Add(new GeometryPrimitive(geo, effectiveFill, pen, elOpacity, elTransform));
            }
        }
    }

    private static Geometry? BuildGeometry(XElement el, string local)
    {
        try
        {
            switch (local)
            {
                case "path":
                {
                    var d = el.Attribute("d")?.Value;
                    return string.IsNullOrWhiteSpace(d) ? null : Geometry.Parse(d);
                }
                case "rect":
                {
                    var x = ParseDouble(el.Attribute("x")?.Value, 0);
                    var y = ParseDouble(el.Attribute("y")?.Value, 0);
                    var w = ParseDouble(el.Attribute("width")?.Value, 0);
                    var h = ParseDouble(el.Attribute("height")?.Value, 0);
                    if (w <= 0 || h <= 0) return null;
                    var rx = ParseDouble(el.Attribute("rx")?.Value, 0);
                    var ry = ParseDouble(el.Attribute("ry")?.Value, rx);
                    return new RectangleGeometry(new Rect(x, y, w, h), rx, ry);
                }
                case "circle":
                {
                    var cx = ParseDouble(el.Attribute("cx")?.Value, 0);
                    var cy = ParseDouble(el.Attribute("cy")?.Value, 0);
                    var r = ParseDouble(el.Attribute("r")?.Value, 0);
                    return r <= 0 ? null : new EllipseGeometry(new Rect(cx - r, cy - r, r * 2, r * 2));
                }
                case "ellipse":
                {
                    var cx = ParseDouble(el.Attribute("cx")?.Value, 0);
                    var cy = ParseDouble(el.Attribute("cy")?.Value, 0);
                    var rx = ParseDouble(el.Attribute("rx")?.Value, 0);
                    var ry = ParseDouble(el.Attribute("ry")?.Value, 0);
                    return rx <= 0 || ry <= 0 ? null : new EllipseGeometry(new Rect(cx - rx, cy - ry, rx * 2, ry * 2));
                }
                case "line":
                {
                    var x1 = ParseDouble(el.Attribute("x1")?.Value, 0);
                    var y1 = ParseDouble(el.Attribute("y1")?.Value, 0);
                    var x2 = ParseDouble(el.Attribute("x2")?.Value, 0);
                    var y2 = ParseDouble(el.Attribute("y2")?.Value, 0);
                    return new LineGeometry(new Point(x1, y1), new Point(x2, y2));
                }
                case "polygon":
                case "polyline":
                {
                    var pts = ParsePoints(el.Attribute("points")?.Value);
                    if (pts.Count < 2) return null;
                    return new PolylineGeometry(pts, isFilled: local == "polygon");
                }
                default:
                    return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private static (double X, double Y, double W, double H) ParseViewBox(XElement root)
    {
        var vb = root.Attribute("viewBox")?.Value;
        if (!string.IsNullOrWhiteSpace(vb))
        {
            var parts = vb.Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 4 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) &&
                double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var w) &&
                double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var h) &&
                w > 0 && h > 0)
            {
                return (x, y, w, h);
            }
        }

        var width = ParseDouble(root.Attribute("width")?.Value, 400);
        var height = ParseDouble(root.Attribute("height")?.Value, 220);
        return (0, 0, width > 0 ? width : 400, height > 0 ? height : 220);
    }

    private static List<Point> ParsePoints(string? raw)
    {
        var list = new List<Point>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        var nums = raw.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < nums.Length; i += 2)
        {
            if (double.TryParse(nums[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                double.TryParse(nums[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            {
                list.Add(new Point(x, y));
            }
        }
        return list;
    }

    private static IBrush? ParseBrush(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("transparent", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (trimmed.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
        {
            return new SolidColorBrush(Color.Parse("#e5e7eb"));
        }
        try
        {
            return new SolidColorBrush(Color.Parse(trimmed));
        }
        catch
        {
            return null;
        }
    }

    private static DashStyle? ParseDashArray(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var list = new List<double>();
        foreach (var part in raw.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            if (double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && val > 0)
            {
                list.Add(val);
            }
        }
        return list.Count > 0 ? new DashStyle(list, 0) : null;
    }

    private static Matrix ParseTransform(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Matrix.Identity;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("translate(", StringComparison.OrdinalIgnoreCase) && trimmed.EndsWith(')'))
        {
            var inner = trimmed[10..^1];
            var parts = inner.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 1 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var tx))
            {
                var ty = parts.Length >= 2 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var py) ? py : 0;
                return Matrix.CreateTranslation(tx, ty);
            }
        }
        return Matrix.Identity;
    }

    private static FontWeight ParseFontWeight(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "bold" or "700" or "800" => FontWeight.Bold,
        "semibold" or "600" => FontWeight.SemiBold,
        "medium" or "500" => FontWeight.Medium,
        _ => FontWeight.Normal
    };

    private static double ParseDouble(string? raw, double fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var clean = raw.Trim().Replace("px", "", StringComparison.OrdinalIgnoreCase).Trim();
        return double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ? val : fallback;
    }
}
