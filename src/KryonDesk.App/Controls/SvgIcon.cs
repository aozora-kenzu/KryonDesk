using System.Collections.Concurrent;
using System.Globalization;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Platform;

namespace KryonDesk.App.Controls;

// Kontrol vektor ringan untuk merender ikon SVG Hugeicons dari Assets/Icons/{IconName}.svg
public sealed class SvgIcon : Control
{
    private static readonly ConcurrentDictionary<string, IReadOnlyList<Geometry>> GeometryCache =
        new(StringComparer.OrdinalIgnoreCase);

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

        var geometries = GeometryCache.GetOrAdd(IconName.Trim(), LoadIconGeometries);
        if (geometries.Count == 0)
        {
            return;
        }

        var brush = Foreground ?? Brushes.White;
        var scale = Math.Min(Bounds.Width / 24.0, Bounds.Height / 24.0);
        var offsetX = (Bounds.Width - 24.0 * scale) / 2.0;
        var offsetY = (Bounds.Height - 24.0 * scale) / 2.0;

        var matrix = Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offsetX, offsetY);
        var pen = new Pen(brush, StrokeThickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

        using (context.PushTransform(matrix))
        {
            foreach (var geo in geometries)
            {
                context.DrawGeometry(null, pen, geo);
            }
        }
    }

    private static IReadOnlyList<Geometry> LoadIconGeometries(string iconName)
    {
        var list = new List<Geometry>();
        var uri = new Uri($"avares://KryonDesk/Assets/Icons/{iconName}.svg");

        try
        {
            if (!AssetLoader.Exists(uri))
            {
                return list;
            }

            using var stream = AssetLoader.Open(uri);
            var doc = XDocument.Load(stream);
            if (doc.Root is null)
            {
                return list;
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
            // Kembalikan list kosong bila SVG gagal diparse
        }

        return list;
    }

    private static double ParseDouble(string? raw) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ? val : 0;
}
