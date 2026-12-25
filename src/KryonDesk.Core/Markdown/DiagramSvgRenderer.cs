using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace KryonDesk.Core.Markdown;

// Konverter & sanitizer ringan tanpa dependency pihak ketiga untuk Live Diagram & Artifact Preview (SVG & Mermaid)
public static partial class DiagramSvgRenderer
{
    public static bool IsPreviewableLanguage(string? language, string? code = null)
    {
        var lang = (language ?? string.Empty).Trim().ToLowerInvariant();
        if (lang is "mermaid" or "svg")
        {
            return true;
        }

        if (lang is "xml" or "html" or "" && !string.IsNullOrWhiteSpace(code))
        {
            var trimmed = code.TrimStart();
            if (trimmed.StartsWith("<svg", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryRenderToSvg(string? language, string? code, out string svgMarkup, out string? error)
    {
        svgMarkup = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(code))
        {
            error = "Diagram source is empty.";
            return false;
        }

        var lang = (language ?? string.Empty).Trim().ToLowerInvariant();
        if (lang == "mermaid")
        {
            return TryRenderMermaidToSvg(code, out svgMarkup, out error);
        }

        return TrySanitizeRawSvg(code, out svgMarkup, out error);
    }

    private const string SvgNamespace = "http://www.w3.org/2000/svg";
    private const string XlinkNamespace = "http://www.w3.org/1999/xlink";
    private const string XmlNamespace = "http://www.w3.org/XML/1998/namespace";

    // Allowlist ketat elemen SVG geometris, teks, gradien, filter, dan struktur yang aman
    private static readonly HashSet<string> AllowedSvgElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "svg", "g", "defs", "symbol", "use", "title", "desc",
        "path", "rect", "circle", "ellipse", "line", "polyline", "polygon",
        "text", "tspan",
        "linearGradient", "radialGradient", "stop",
        "clipPath", "mask", "marker", "pattern",
        "filter", "feGaussianBlur", "feDropShadow", "feOffset", "feBlend", "feColorMatrix", "feMerge", "feMergeNode"
    };

    // Allowlist ketat atribut SVG yang aman (nilai href/url/style divalidasi terpisah)
    private static readonly HashSet<string> AllowedSvgAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "class", "viewBox", "preserveAspectRatio", "version",
        "x", "y", "x1", "y1", "x2", "y2", "cx", "cy", "r", "rx", "ry",
        "dx", "dy", "fx", "fy", "fr",
        "width", "height", "d", "points", "pathLength",
        "transform", "transform-origin",
        "fill", "fill-opacity", "fill-rule",
        "stroke", "stroke-width", "stroke-opacity", "stroke-linecap", "stroke-linejoin",
        "stroke-miterlimit", "stroke-dasharray", "stroke-dashoffset",
        "opacity", "color", "visibility", "display", "overflow", "paint-order",
        "shape-rendering", "text-rendering", "vector-effect",
        "font-family", "font-size", "font-weight", "font-style", "font-variant",
        "text-anchor", "dominant-baseline", "alignment-baseline", "baseline-shift",
        "letter-spacing", "word-spacing", "text-decoration", "space",
        "offset", "stop-color", "stop-opacity",
        "gradientUnits", "gradientTransform", "spreadMethod",
        "clip-path", "clip-rule", "clipPathUnits",
        "mask", "maskUnits", "maskContentUnits",
        "marker-start", "marker-mid", "marker-end",
        "markerWidth", "markerHeight", "markerUnits", "refX", "refY", "orient",
        "patternUnits", "patternContentUnits", "patternTransform",
        "filter", "filterUnits", "primitiveUnits",
        "in", "in2", "result", "stdDeviation", "mode", "type", "values",
        "flood-color", "flood-opacity", "edgeMode",
        "href", "style",
        "role", "aria-label", "aria-hidden", "aria-labelledby", "aria-describedby"
    };

    public static bool TrySanitizeRawSvg(string rawSvg, out string sanitizedSvg, out string? error)
    {
        sanitizedSvg = string.Empty;
        error = null;

        try
        {
            var trimmed = rawSvg.Trim();
            var svgStart = trimmed.IndexOf("<svg", StringComparison.OrdinalIgnoreCase);
            if (svgStart < 0)
            {
                error = "No <svg> root element found.";
                return false;
            }

            // Tolak dokumen yang mengandung processing instruction berbahaya (mis. <?xml-stylesheet?>) sebelum <svg>
            var prefix = trimmed[..svgStart];
            if (prefix.Contains("<?xml-stylesheet", StringComparison.OrdinalIgnoreCase))
            {
                error = "Processing instruction xml-stylesheet is not allowed in SVG.";
                return false;
            }

            var xmlPayload = trimmed[svgStart..];
            var readerSettings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 1024,
                MaxCharactersInDocument = 2_000_000
            };

            XDocument doc;
            using (var sr = new StringReader(xmlPayload))
            using (var xmlReader = XmlReader.Create(sr, readerSettings))
            {
                doc = XDocument.Load(xmlReader, LoadOptions.None);
            }

            if (doc.Root is null || !doc.Root.Name.LocalName.Equals("svg", StringComparison.OrdinalIgnoreCase))
            {
                error = "Invalid SVG root element.";
                return false;
            }

            var rootNs = doc.Root.Name.NamespaceName;
            if (!string.IsNullOrEmpty(rootNs) && !rootNs.Equals(SvgNamespace, StringComparison.Ordinal))
            {
                error = "Invalid SVG root namespace.";
                return false;
            }

            // Hapus seluruh XProcessingInstruction, XDocumentType, dan XComment di seluruh dokumen
            foreach (var node in doc.DescendantNodes().Where(n => n is XProcessingInstruction or XDocumentType or XComment).ToList())
            {
                node.Remove();
            }

            // Hapus seluruh elemen di luar allowlist (termasuk <style>, <script>, <foreignObject>, <iframe>, <object>, <embed>, <image>, <animate*>, <set>, <a>)
            foreach (var el in doc.Root.Descendants().ToList())
            {
                if (el.Parent is null) continue;
                var ns = el.Name.NamespaceName;
                var allowedNs = string.IsNullOrEmpty(ns) || ns.Equals(SvgNamespace, StringComparison.Ordinal);
                if (!allowedNs || !AllowedSvgElements.Contains(el.Name.LocalName))
                {
                    el.Remove();
                }
            }

            // Sanitasi atribut setiap elemen tersisa berdasarkan allowlist ketat
            foreach (var el in doc.Root.DescendantsAndSelf())
            {
                foreach (var attr in el.Attributes().ToList())
                {
                    if (attr.IsNamespaceDeclaration)
                    {
                        var nsVal = attr.Value;
                        var isAllowedDecl =
                            (attr.Name.LocalName == "xmlns" && nsVal.Equals(SvgNamespace, StringComparison.Ordinal)) ||
                            (attr.Name.LocalName == "xlink" && nsVal.Equals(XlinkNamespace, StringComparison.Ordinal));
                        if (!isAllowedDecl)
                        {
                            attr.Remove();
                        }
                        continue;
                    }

                    var localName = attr.Name.LocalName;
                    var attrNs = attr.Name.NamespaceName;

                    // Blokir atribut event handler dan namespace selain xlink:href / xml:space
                    if (localName.StartsWith("on", StringComparison.OrdinalIgnoreCase))
                    {
                        attr.Remove();
                        continue;
                    }

                    if (!string.IsNullOrEmpty(attrNs))
                    {
                        var allowedNamespaced =
                            (attrNs.Equals(XlinkNamespace, StringComparison.Ordinal) && localName.Equals("href", StringComparison.OrdinalIgnoreCase)) ||
                            (attrNs.Equals(XmlNamespace, StringComparison.Ordinal) && localName.Equals("space", StringComparison.OrdinalIgnoreCase));
                        if (!allowedNamespaced)
                        {
                            attr.Remove();
                            continue;
                        }
                    }

                    if (!AllowedSvgAttributes.Contains(localName))
                    {
                        attr.Remove();
                        continue;
                    }

                    if (localName.Equals("href", StringComparison.OrdinalIgnoreCase))
                    {
                        // Hanya izinkan referensi fragmen lokal #id yang valid
                        var trimmedHref = attr.Value.Trim();
                        if (!LocalFragmentIdRegex().IsMatch(trimmedHref))
                        {
                            attr.Remove();
                        }
                        else
                        {
                            attr.Value = trimmedHref;
                        }
                        continue;
                    }

                    if (localName.Equals("style", StringComparison.OrdinalIgnoreCase))
                    {
                        var safeStyle = SanitizeInlineSvgStyle(attr.Value);
                        if (string.IsNullOrEmpty(safeStyle))
                        {
                            attr.Remove();
                        }
                        else
                        {
                            attr.Value = safeStyle;
                        }
                        continue;
                    }

                    if (!IsSafeSvgAttributeValue(attr.Value))
                    {
                        attr.Remove();
                    }
                }
            }

            sanitizedSvg = doc.Root.ToString(SaveOptions.DisableFormatting);
            return true;
        }
        catch (Exception ex)
        {
            error = $"SVG parse error: {ex.Message}";
            return false;
        }
    }

    private static bool IsSafeSvgAttributeValue(string value)
    {
        if (string.IsNullOrEmpty(value)) return true;

        // Blokir skema skrip/eksternal, CSS expression, dan url(...) non-fragmen lokal
        if (DangerousValueTokenRegex().IsMatch(value))
        {
            return false;
        }

        foreach (Match match in CssUrlCallRegex().Matches(value))
        {
            var inner = match.Groups["target"].Value.Trim().Trim('\'', '"');
            if (!LocalFragmentIdRegex().IsMatch(inner))
            {
                return false;
            }
        }

        return true;
    }

    private static string SanitizeInlineSvgStyle(string rawStyle)
    {
        if (string.IsNullOrWhiteSpace(rawStyle)) return string.Empty;

        // Hapus komentar CSS secara linear O(N) agar tidak dipakai menyelipkan token berbahaya atau ReDoS
        var stripped = StripCssComments(rawStyle);
        if (stripped.Contains('\\') || DangerousStyleKeywordRegex().IsMatch(stripped))
        {
            return string.Empty;
        }

        var safeDeclarations = new List<string>();
        foreach (var part in stripped.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var colonIdx = part.IndexOf(':');
            if (colonIdx <= 0) continue;

            var prop = part[..colonIdx].Trim();
            var val = part[(colonIdx + 1)..].Trim();
            if (string.IsNullOrEmpty(prop) || string.IsNullOrEmpty(val)) continue;

            // Hanya izinkan properti CSS presentasi yang masuk dalam allowlist atribut SVG (kecuali style/href/id/class)
            if (prop.Equals("style", StringComparison.OrdinalIgnoreCase) ||
                prop.Equals("href", StringComparison.OrdinalIgnoreCase) ||
                !AllowedSvgAttributes.Contains(prop))
            {
                continue;
            }

            if (!IsSafeSvgAttributeValue(val))
            {
                continue;
            }

            safeDeclarations.Add($"{prop}:{val}");
        }

        return string.Join(";", safeDeclarations);
    }

    public static bool TryRenderMermaidToSvg(string mermaidSource, out string svgMarkup, out string? error)
    {
        svgMarkup = string.Empty;
        error = null;

        var lines = mermaidSource
            .Replace("\r\n", "\n")
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith("%%", StringComparison.Ordinal))
            .ToList();

        if (lines.Count == 0)
        {
            error = "Empty Mermaid diagram.";
            return false;
        }

        var header = lines[0];
        if (header.StartsWith("sequenceDiagram", StringComparison.OrdinalIgnoreCase))
        {
            svgMarkup = RenderSequenceDiagram(lines.Skip(1).ToList());
            return true;
        }

        if (header.StartsWith("pie", StringComparison.OrdinalIgnoreCase))
        {
            svgMarkup = RenderPieDiagram(lines);
            return true;
        }

        if (header.StartsWith("flowchart", StringComparison.OrdinalIgnoreCase) ||
            header.StartsWith("graph", StringComparison.OrdinalIgnoreCase))
        {
            var isHorizontal = header.Contains("LR", StringComparison.OrdinalIgnoreCase) ||
                               header.Contains("RL", StringComparison.OrdinalIgnoreCase);
            svgMarkup = RenderFlowchartDiagram(lines.Skip(1).ToList(), isHorizontal);
            return true;
        }

        // Fallback: coba parsing sebagai flowchart sederhana bila mengandung operator panah
        if (lines.Any(l => l.Contains("-->", StringComparison.Ordinal) || l.Contains("->", StringComparison.Ordinal)))
        {
            svgMarkup = RenderFlowchartDiagram(lines, isHorizontal: false);
            return true;
        }

        svgMarkup = RenderFallbackCard(header, lines.Skip(1).Take(8).ToList());
        return true;
    }

    private enum FlowNodeShape
    {
        Rect,
        Rounded,
        Stadium,
        Diamond,
        Circle
    }

    private sealed class FlowNode
    {
        public required string Id { get; init; }
        public string Label { get; set; } = string.Empty;
        public FlowNodeShape Shape { get; set; } = FlowNodeShape.Rect;
        public int Rank { get; set; }
        public int OrderInRank { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
    }

    private sealed record FlowEdge(string FromId, string ToId, string Label, bool Dashed, bool Thick);

    private static string RenderFlowchartDiagram(List<string> lines, bool isHorizontal)
    {
        var nodes = new Dictionary<string, FlowNode>(StringComparer.OrdinalIgnoreCase);
        var nodeOrder = new List<FlowNode>();
        var edges = new List<FlowEdge>();

        FlowNode GetOrAddNode(string rawToken)
        {
            var (id, label, shape) = ParseNodeToken(rawToken);
            if (!nodes.TryGetValue(id, out var existing))
            {
                existing = new FlowNode { Id = id, Label = label, Shape = shape };
                nodes[id] = existing;
                nodeOrder.Add(existing);
            }
            else if (!string.IsNullOrWhiteSpace(label) && !string.Equals(label, id, StringComparison.Ordinal))
            {
                existing.Label = label;
                if (shape != FlowNodeShape.Rect) existing.Shape = shape;
            }
            return existing;
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd(';').Trim();
            if (line.StartsWith("subgraph", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("end", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("classDef ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("class ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("style ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("linkStyle ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Tangani edge tunggal maupun berantai (mis. A --> B --> C) secara linear tanpa regex backtracking
            var parsedEdges = ParseFlowchartEdgeChain(line);
            if (parsedEdges.Count > 0)
            {
                foreach (var parsed in parsedEdges)
                {
                    var from = GetOrAddNode(parsed.LeftRaw);
                    var to = GetOrAddNode(parsed.RightRaw);
                    edges.Add(new FlowEdge(from.Id, to.Id, parsed.Label, parsed.Dashed, parsed.Thick));
                }
            }
            else
            {
                // Definisi node tunggal tanpa panah
                var (id, label, shape) = ParseNodeToken(line);
                if (!string.IsNullOrWhiteSpace(id) && !id.Contains(' '))
                {
                    GetOrAddNode(line);
                }
            }
        }

        if (nodeOrder.Count == 0)
        {
            return RenderFallbackCard("Mermaid Flowchart", lines.Take(6).ToList());
        }

        // Hitung rank tiap node (BFS topological layering)
        var inDegree = nodeOrder.ToDictionary(n => n.Id, _ => 0, StringComparer.OrdinalIgnoreCase);
        var outgoing = nodeOrder.ToDictionary(n => n.Id, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var e in edges)
        {
            if (outgoing.TryGetValue(e.FromId, out var list)) list.Add(e.ToId);
            if (inDegree.ContainsKey(e.ToId)) inDegree[e.ToId]++;
        }

        var roots = nodeOrder.Where(n => inDegree[n.Id] == 0).ToList();
        if (roots.Count == 0) roots.Add(nodeOrder[0]);

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Id, int Rank)>();
        foreach (var r in roots)
        {
            queue.Enqueue((r.Id, 0));
            visited.Add(r.Id);
        }

        void RunBfs()
        {
            while (queue.Count > 0)
            {
                var (currId, rank) = queue.Dequeue();
                var curr = nodes[currId];
                if (rank > curr.Rank) curr.Rank = rank;

                foreach (var nextId in outgoing[currId])
                {
                    if (!visited.Contains(nextId))
                    {
                        visited.Add(nextId);
                        nodes[nextId].Rank = Math.Max(nodes[nextId].Rank, rank + 1);
                        queue.Enqueue((nextId, rank + 1));
                    }
                    else if (nodes[nextId].Rank <= rank && !string.Equals(nextId, currId, StringComparison.OrdinalIgnoreCase))
                    {
                        // Hindari siklus tak terbatas dengan batas maksimum rank
                        var nextRank = Math.Min(nodeOrder.Count, rank + 1);
                        if (nextRank > nodes[nextId].Rank) nodes[nextId].Rank = nextRank;
                    }
                }
            }
        }

        RunBfs();

        // Kunjungi komponen siklik yang terputus agar node tidak seluruhnya menumpuk di Rank = 0
        foreach (var node in nodeOrder)
        {
            if (!visited.Contains(node.Id))
            {
                visited.Add(node.Id);
                queue.Enqueue((node.Id, 0));
                RunBfs();
            }
        }

        // Hitung dimensi tiap node
        foreach (var n in nodeOrder)
        {
            var labelLen = Math.Max(3, n.Label.Length);
            n.Width = Math.Clamp(labelLen * 7.6 + 34, 96, 230);
            n.Height = n.Shape == FlowNodeShape.Diamond ? 56 : 42;
            if (n.Shape == FlowNodeShape.Circle)
            {
                var d = Math.Clamp(Math.Max(n.Width * 0.72, 54), 54, 110);
                n.Width = d;
                n.Height = d;
            }
        }

        var byRank = nodeOrder
            .GroupBy(n => n.Rank)
            .OrderBy(g => g.Key)
            .ToList();

        const double pad = 28;
        const double rankGap = 62;
        const double siblingGap = 28;

        double totalW = 0;
        double totalH = 0;

        if (!isHorizontal)
        {
            // Top-Down (TD/TB)
            var rankWidths = byRank.Select(g => g.Sum(n => n.Width) + Math.Max(0, g.Count() - 1) * siblingGap).ToList();
            var maxRankW = rankWidths.Count > 0 ? rankWidths.Max() : 200;
            totalW = maxRankW + pad * 2;

            var y = pad;
            for (var rIdx = 0; rIdx < byRank.Count; rIdx++)
            {
                var group = byRank[rIdx].ToList();
                var rowH = group.Max(n => n.Height);
                var rowW = rankWidths[rIdx];
                var x = (totalW - rowW) / 2.0;

                foreach (var n in group)
                {
                    n.X = x;
                    n.Y = y + (rowH - n.Height) / 2.0;
                    x += n.Width + siblingGap;
                }

                y += rowH + rankGap;
            }

            totalH = Math.Max(140, y - rankGap + pad);
        }
        else
        {
            // Left-Right (LR)
            var rankHeights = byRank.Select(g => g.Sum(n => n.Height) + Math.Max(0, g.Count() - 1) * siblingGap).ToList();
            var maxRankH = rankHeights.Count > 0 ? rankHeights.Max() : 140;
            totalH = maxRankH + pad * 2;

            var x = pad;
            for (var rIdx = 0; rIdx < byRank.Count; rIdx++)
            {
                var group = byRank[rIdx].ToList();
                var colW = group.Max(n => n.Width);
                var colH = rankHeights[rIdx];
                var y = (totalH - colH) / 2.0;

                foreach (var n in group)
                {
                    n.X = x + (colW - n.Width) / 2.0;
                    n.Y = y;
                    y += n.Height + siblingGap;
                }

                x += colW + rankGap;
            }

            totalW = Math.Max(260, x - rankGap + pad);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {F(totalW)} {F(totalH)}\" width=\"{F(totalW)}\" height=\"{F(totalH)}\">");
        sb.AppendLine($"<rect x=\"0\" y=\"0\" width=\"{F(totalW)}\" height=\"{F(totalH)}\" rx=\"10\" fill=\"#0b0b0f\" />");

        // Gambar garis & panah lebih dulu di belakang node
        foreach (var edge in edges)
        {
            if (!nodes.TryGetValue(edge.FromId, out var from) || !nodes.TryGetValue(edge.ToId, out var to))
            {
                continue;
            }

            double x1, y1, x2, y2;
            if (!isHorizontal)
            {
                x1 = from.X + from.Width / 2.0;
                y1 = from.Y + from.Height;
                x2 = to.X + to.Width / 2.0;
                y2 = to.Y;
            }
            else
            {
                x1 = from.X + from.Width;
                y1 = from.Y + from.Height / 2.0;
                x2 = to.X;
                y2 = to.Y + to.Height / 2.0;
            }

            var strokeW = edge.Thick ? "2.4" : "1.5";
            var dashAttr = edge.Dashed ? " stroke-dasharray=\"5 4\"" : string.Empty;
            var strokeColor = edge.Thick ? "#60a5fa" : "#525264";

            // Kurva kubik halus antar node
            string pathData;
            if (!isHorizontal)
            {
                var midY = (y1 + y2) / 2.0;
                pathData = $"M {F(x1)} {F(y1)} C {F(x1)} {F(midY)} {F(x2)} {F(midY)} {F(x2)} {F(y2)}";
            }
            else
            {
                var midX = (x1 + x2) / 2.0;
                pathData = $"M {F(x1)} {F(y1)} C {F(midX)} {F(y1)} {F(midX)} {F(y2)} {F(x2)} {F(y2)}";
            }

            sb.AppendLine($"<path d=\"{pathData}\" fill=\"none\" stroke=\"{strokeColor}\" stroke-width=\"{strokeW}\"{dashAttr} />");

            // Arrowhead segitiga di titik tujuan
            AppendArrowHead(sb, x1, y1, x2, y2, isHorizontal, strokeColor);

            // Label edge (pill gelap di tengah jalur)
            if (!string.IsNullOrWhiteSpace(edge.Label))
            {
                var mx = (x1 + x2) / 2.0;
                var my = (y1 + y2) / 2.0;
                var pillW = Math.Clamp(edge.Label.Length * 6.5 + 14, 34, 150);
                sb.AppendLine($"<rect x=\"{F(mx - pillW / 2.0)}\" y=\"{F(my - 10)}\" width=\"{F(pillW)}\" height=\"20\" rx=\"6\" fill=\"#14141c\" stroke=\"#2b2b38\" stroke-width=\"1\" />");
                sb.AppendLine($"<text x=\"{F(mx)}\" y=\"{F(my + 4)}\" text-anchor=\"middle\" font-size=\"10.5\" fill=\"#a1a1aa\">{Esc(Truncate(edge.Label, 22))}</text>");
            }
        }

        // Gambar setiap node
        foreach (var n in nodeOrder)
        {
            var cx = n.X + n.Width / 2.0;
            var cy = n.Y + n.Height / 2.0;
            var fill = n.Shape == FlowNodeShape.Diamond ? "#1b1628" : "#151824";
            var stroke = n.Shape == FlowNodeShape.Diamond ? "#a78bfa" : "#3b82f6";

            switch (n.Shape)
            {
                case FlowNodeShape.Diamond:
                {
                    var pts = $"{F(cx)},{F(n.Y)} {F(n.X + n.Width)},{F(cy)} {F(cx)},{F(n.Y + n.Height)} {F(n.X)},{F(cy)}";
                    sb.AppendLine($"<polygon points=\"{pts}\" fill=\"{fill}\" stroke=\"{stroke}\" stroke-width=\"1.5\" />");
                    break;
                }
                case FlowNodeShape.Circle:
                {
                    var r = n.Width / 2.0;
                    sb.AppendLine($"<circle cx=\"{F(cx)}\" cy=\"{F(cy)}\" r=\"{F(r)}\" fill=\"{fill}\" stroke=\"#34d399\" stroke-width=\"1.5\" />");
                    break;
                }
                case FlowNodeShape.Stadium:
                {
                    sb.AppendLine($"<rect x=\"{F(n.X)}\" y=\"{F(n.Y)}\" width=\"{F(n.Width)}\" height=\"{F(n.Height)}\" rx=\"{F(n.Height / 2.0)}\" fill=\"{fill}\" stroke=\"#34d399\" stroke-width=\"1.5\" />");
                    break;
                }
                case FlowNodeShape.Rounded:
                {
                    sb.AppendLine($"<rect x=\"{F(n.X)}\" y=\"{F(n.Y)}\" width=\"{F(n.Width)}\" height=\"{F(n.Height)}\" rx=\"10\" fill=\"{fill}\" stroke=\"{stroke}\" stroke-width=\"1.5\" />");
                    break;
                }
                default:
                {
                    sb.AppendLine($"<rect x=\"{F(n.X)}\" y=\"{F(n.Y)}\" width=\"{F(n.Width)}\" height=\"{F(n.Height)}\" rx=\"6\" fill=\"{fill}\" stroke=\"{stroke}\" stroke-width=\"1.5\" />");
                    break;
                }
            }

            sb.AppendLine($"<text x=\"{F(cx)}\" y=\"{F(cy + 4)}\" text-anchor=\"middle\" font-size=\"12\" font-weight=\"500\" fill=\"#f3f4f6\">{Esc(Truncate(n.Label, 28))}</text>");
        }

        sb.AppendLine("</svg>");
        return sb.ToString();
    }

    private static string RenderSequenceDiagram(List<string> lines)
    {
        var participants = new List<(string Id, string Label)>();
        var participantSet = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var messages = new List<(int FromIdx, int ToIdx, string Text, bool Dashed)>();

        int EnsureParticipant(string id, string? alias = null)
        {
            if (participantSet.TryGetValue(id, out var idx)) return idx;
            var next = participants.Count;
            participants.Add((id, string.IsNullOrWhiteSpace(alias) ? id : alias));
            participantSet[id] = next;
            return next;
        }

        foreach (var line in lines)
        {
            var partMatch = SeqParticipantRegex().Match(line);
            if (partMatch.Success)
            {
                var id = partMatch.Groups["id"].Value.Trim();
                var alias = partMatch.Groups["alias"].Value.Trim();
                EnsureParticipant(id, alias);
                continue;
            }

            var msgMatch = SeqMessageRegex().Match(line);
            if (msgMatch.Success)
            {
                var from = msgMatch.Groups["from"].Value.Trim();
                var arrow = msgMatch.Groups["arrow"].Value.Trim();
                var to = msgMatch.Groups["to"].Value.Trim();
                var text = msgMatch.Groups["text"].Value.Trim();

                var fromIdx = EnsureParticipant(from);
                var toIdx = EnsureParticipant(to);
                messages.Add((fromIdx, toIdx, text, arrow.StartsWith("--", StringComparison.Ordinal)));
            }
        }

        if (participants.Count == 0)
        {
            return RenderFallbackCard("Mermaid Sequence Diagram", lines.Take(6).ToList());
        }

        const double padX = 32;
        const double padY = 24;
        const double colGap = 158;
        const double boxW = 122;
        const double boxH = 36;
        const double rowStep = 44;

        var totalW = Math.Max(320, padX * 2 + (participants.Count - 1) * colGap + boxW);
        var totalH = Math.Max(160, padY * 2 + boxH + 26 + Math.Max(1, messages.Count) * rowStep + 22);

        var sb = new StringBuilder();
        sb.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {F(totalW)} {F(totalH)}\" width=\"{F(totalW)}\" height=\"{F(totalH)}\">");
        sb.AppendLine($"<rect x=\"0\" y=\"0\" width=\"{F(totalW)}\" height=\"{F(totalH)}\" rx=\"10\" fill=\"#0b0b0f\" />");

        // Lifelines & participant headers
        var colCenters = new double[participants.Count];
        for (var i = 0; i < participants.Count; i++)
        {
            var bx = padX + i * colGap;
            var cx = bx + boxW / 2.0;
            colCenters[i] = cx;
            sb.AppendLine($"<line x1=\"{F(cx)}\" y1=\"{F(padY + boxH)}\" x2=\"{F(cx)}\" y2=\"{F(totalH - 18)}\" stroke=\"#2b2b38\" stroke-width=\"1.2\" stroke-dasharray=\"4 4\" />");
            sb.AppendLine($"<rect x=\"{F(bx)}\" y=\"{F(padY)}\" width=\"{F(boxW)}\" height=\"{F(boxH)}\" rx=\"8\" fill=\"#151824\" stroke=\"#3b82f6\" stroke-width=\"1.4\" />");
            sb.AppendLine($"<text x=\"{F(cx)}\" y=\"{F(padY + 22)}\" text-anchor=\"middle\" font-size=\"12\" font-weight=\"600\" fill=\"#f3f4f6\">{Esc(Truncate(participants[i].Label, 16))}</text>");
        }

        // Messages
        var y = padY + boxH + 34;
        foreach (var (fromIdx, toIdx, text, dashed) in messages)
        {
            var x1 = colCenters[fromIdx];
            var x2 = colCenters[toIdx];
            var color = dashed ? "#a78bfa" : "#60a5fa";
            var dashAttr = dashed ? " stroke-dasharray=\"5 3\"" : string.Empty;

            if (fromIdx == toIdx)
            {
                var loopW = 36;
                var loopH = 18;
                sb.AppendLine($"<path d=\"M {F(x1)} {F(y)} L {F(x1 + loopW)} {F(y)} L {F(x1 + loopW)} {F(y + loopH)} L {F(x1)} {F(y + loopH)}\" fill=\"none\" stroke=\"{color}\" stroke-width=\"1.5\"{dashAttr} />");
                sb.AppendLine($"<text x=\"{F(x1 + loopW + 6)}\" y=\"{F(y + 12)}\" text-anchor=\"start\" font-size=\"11\" fill=\"#d4d4d8\">{Esc(Truncate(text, 28))}</text>");
            }
            else
            {
                sb.AppendLine($"<line x1=\"{F(x1)}\" y1=\"{F(y)}\" x2=\"{F(x2)}\" y2=\"{F(y)}\" stroke=\"{color}\" stroke-width=\"1.5\"{dashAttr} />");
                var dir = x2 > x1 ? 1.0 : -1.0;
                var ax = x2 - dir * 8;
                sb.AppendLine($"<polygon points=\"{F(x2)},{F(y)} {F(ax)},{F(y - 4.5)} {F(ax)},{F(y + 4.5)}\" fill=\"{color}\" />");
                sb.AppendLine($"<text x=\"{F((x1 + x2) / 2.0)}\" y=\"{F(y - 7)}\" text-anchor=\"middle\" font-size=\"11\" fill=\"#d4d4d8\">{Esc(Truncate(text, 34))}</text>");
            }
            y += rowStep;
        }

        sb.AppendLine("</svg>");
        return sb.ToString();
    }

    private static string RenderPieDiagram(List<string> lines)
    {
        var title = "Pie Chart";
        var slices = new List<(string Label, double Value)>();

        foreach (var line in lines)
        {
            if (line.StartsWith("pie", StringComparison.OrdinalIgnoreCase))
            {
                var idx = line.IndexOf("title ", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0) title = line[(idx + 6)..].Trim();
                continue;
            }
            if (line.StartsWith("title ", StringComparison.OrdinalIgnoreCase))
            {
                title = line[6..].Trim();
                continue;
            }

            var m = PieSliceRegex().Match(line);
            if (m.Success &&
                double.TryParse(m.Groups["val"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) &&
                double.IsFinite(val) &&
                val > 0)
            {
                slices.Add((m.Groups["label"].Value.Trim(), val));
            }
        }

        if (slices.Count == 0)
        {
            return RenderFallbackCard(title, lines.Skip(1).Take(6).ToList());
        }

        var palette = new[] { "#3b82f6", "#34d399", "#a78bfa", "#fbbf24", "#f87171", "#38bdf8", "#fb923c", "#f472b6" };
        var total = slices.Sum(s => s.Value);
        if (!double.IsFinite(total) || total <= 0)
        {
            return RenderFallbackCard(title, lines.Skip(1).Take(6).ToList());
        }
        const double totalW = 500;
        var totalH = Math.Max(220, 64 + slices.Count * 24 + 24);
        const double cx = 125;
        var cy = totalH / 2.0 + 12;
        const double r = 74;

        var sb = new StringBuilder();
        sb.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {F(totalW)} {F(totalH)}\" width=\"{F(totalW)}\" height=\"{F(totalH)}\">");
        sb.AppendLine($"<rect x=\"0\" y=\"0\" width=\"{F(totalW)}\" height=\"{F(totalH)}\" rx=\"10\" fill=\"#0b0b0f\" />");
        sb.AppendLine($"<text x=\"{F(totalW / 2.0)}\" y=\"28\" text-anchor=\"middle\" font-size=\"13.5\" font-weight=\"600\" fill=\"#f3f4f6\">{Esc(title)}</text>");

        var startAngle = -Math.PI / 2.0;
        for (var i = 0; i < slices.Count; i++)
        {
            var (label, val) = slices[i];
            var frac = val / total;
            var sweep = frac * Math.PI * 2.0;
            var endAngle = startAngle + sweep;
            var color = palette[i % palette.Length];

            if (slices.Count == 1)
            {
                sb.AppendLine($"<circle cx=\"{F(cx)}\" cy=\"{F(cy)}\" r=\"{F(r)}\" fill=\"{color}\" />");
            }
            else
            {
                var x1 = cx + r * Math.Cos(startAngle);
                var y1 = cy + r * Math.Sin(startAngle);
                var x2 = cx + r * Math.Cos(endAngle);
                var y2 = cy + r * Math.Sin(endAngle);
                var largeArc = sweep > Math.PI ? 1 : 0;
                sb.AppendLine($"<path d=\"M {F(cx)} {F(cy)} L {F(x1)} {F(y1)} A {F(r)} {F(r)} 0 {largeArc} 1 {F(x2)} {F(y2)} Z\" fill=\"{color}\" stroke=\"#0b0b0f\" stroke-width=\"1.5\" />");
            }

            var ly = 56 + i * 24;
            sb.AppendLine($"<rect x=\"246\" y=\"{F(ly - 10)}\" width=\"12\" height=\"12\" rx=\"3\" fill=\"{color}\" />");
            sb.AppendLine($"<text x=\"266\" y=\"{F(ly)}\" text-anchor=\"start\" font-size=\"11.5\" fill=\"#e5e7eb\">{Esc(Truncate(label, 24))} ({frac * 100:0.#}%)</text>");

            startAngle = endAngle;
        }

        sb.AppendLine("</svg>");
        return sb.ToString();
    }

    private static string RenderFallbackCard(string title, List<string> previewLines)
    {
        var height = Math.Max(110, 56 + previewLines.Count * 20);
        const double width = 480;
        var sb = new StringBuilder();
        sb.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {F(width)} {F(height)}\" width=\"{F(width)}\" height=\"{F(height)}\">");
        sb.AppendLine($"<rect x=\"0\" y=\"0\" width=\"{F(width)}\" height=\"{F(height)}\" rx=\"10\" fill=\"#0b0b0f\" stroke=\"#24242e\" stroke-width=\"1\" />");
        sb.AppendLine($"<text x=\"18\" y=\"28\" font-size=\"13\" font-weight=\"600\" fill=\"#60a5fa\">{Esc(Truncate(title, 54))}</text>");
        var y = 52;
        foreach (var line in previewLines)
        {
            sb.AppendLine($"<text x=\"18\" y=\"{y}\" font-size=\"11\" fill=\"#a1a1aa\">{Esc(Truncate(line, 66))}</text>");
            y += 20;
        }
        sb.AppendLine("</svg>");
        return sb.ToString();
    }

    private static void AppendArrowHead(StringBuilder sb, double x1, double y1, double x2, double y2, bool isHorizontal, string color)
    {
        if (!isHorizontal)
        {
            var dir = y2 >= y1 ? 1.0 : -1.0;
            var ay = y2 - dir * 8;
            sb.AppendLine($"<polygon points=\"{F(x2)},{F(y2)} {F(x2 - 4.5)},{F(ay)} {F(x2 + 4.5)},{F(ay)}\" fill=\"{color}\" />");
        }
        else
        {
            var dir = x2 >= x1 ? 1.0 : -1.0;
            var ax = x2 - dir * 8;
            sb.AppendLine($"<polygon points=\"{F(x2)},{F(y2)} {F(ax)},{F(y2 - 4.5)} {F(ax)},{F(y2 + 4.5)}\" fill=\"{color}\" />");
        }
    }

    private static (string Id, string Label, FlowNodeShape Shape) ParseNodeToken(string raw)
    {
        var token = raw.Trim();
        var m = NodeShapeRegex().Match(token);
        if (!m.Success)
        {
            var clean = token.Trim('"', '\'');
            return (clean, clean, FlowNodeShape.Rect);
        }

        var id = m.Groups["id"].Value.Trim();
        var open = m.Groups["open"].Value;
        var label = m.Groups["label"].Value.Trim().Trim('"', '\'');
        var shape = open switch
        {
            "{" or "{{" => FlowNodeShape.Diamond,
            "((" => FlowNodeShape.Circle,
            "([" => FlowNodeShape.Stadium,
            "(" => FlowNodeShape.Rounded,
            _ => FlowNodeShape.Rect
        };
        return (id, string.IsNullOrWhiteSpace(label) ? id : label, shape);
    }

    private sealed record FlowEdgeParsed(string LeftRaw, string RightRaw, string Label, bool Dashed, bool Thick);

    private static List<FlowEdgeParsed> ParseFlowchartEdgeChain(string line)
    {
        var results = new List<FlowEdgeParsed>();
        var bracketDepth = 0;
        var inDoubleQuote = false;
        var segStart = 0;
        var i = 0;

        var tokens = new List<(string NodeText, string Arrow, string Label)>();
        string? pendingArrow = null;
        string? pendingLabel = null;

        while (i < line.Length)
        {
            var ch = line[i];
            if (inDoubleQuote)
            {
                if (ch == '"' && (i == 0 || line[i - 1] != '\\'))
                {
                    inDoubleQuote = false;
                }
                i++;
                continue;
            }

            if (ch == '"')
            {
                inDoubleQuote = true;
                i++;
                continue;
            }

            if (ch is '[' or '(' or '{')
            {
                bracketDepth++;
                i++;
                continue;
            }

            if (ch is ']' or ')' or '}')
            {
                if (bracketDepth > 0) bracketDepth--;
                i++;
                continue;
            }

            if (bracketDepth == 0 && TryMatchFlowArrow(line, i, out var arrow, out var label, out var advance))
            {
                var nodeText = line[segStart..i].Trim();
                if (!string.IsNullOrWhiteSpace(nodeText))
                {
                    tokens.Add((nodeText, pendingArrow ?? string.Empty, pendingLabel ?? string.Empty));
                    pendingArrow = arrow;
                    pendingLabel = label;
                }
                i += advance;
                segStart = i;
                continue;
            }

            i++;
        }

        if (pendingArrow is not null)
        {
            var lastNode = line[segStart..].Trim();
            if (!string.IsNullOrWhiteSpace(lastNode))
            {
                tokens.Add((lastNode, pendingArrow, pendingLabel ?? string.Empty));
            }
        }

        for (var idx = 0; idx + 1 < tokens.Count; idx++)
        {
            results.Add(new FlowEdgeParsed(
                tokens[idx].NodeText,
                tokens[idx + 1].NodeText,
                tokens[idx + 1].Label,
                tokens[idx + 1].Arrow.Contains('.'),
                tokens[idx + 1].Arrow.Contains('=')));
        }

        return results;
    }

    private static bool TryMatchFlowArrow(string line, int index, out string arrow, out string label, out int advance)
    {
        arrow = string.Empty;
        label = string.Empty;
        advance = 0;

        var rem = line.AsSpan(index);
        if (rem.StartsWith("-.->", StringComparison.Ordinal))
        {
            arrow = "-.->";
            advance = 4;
        }
        else if (rem.StartsWith("==>", StringComparison.Ordinal))
        {
            arrow = "==>";
            advance = 3;
        }
        else if (rem.StartsWith("-->", StringComparison.Ordinal))
        {
            arrow = "-->";
            advance = 3;
        }
        else if (rem.StartsWith("---", StringComparison.Ordinal))
        {
            arrow = "---";
            advance = 3;
        }
        else if (rem.StartsWith("->", StringComparison.Ordinal))
        {
            arrow = "->";
            advance = 2;
        }
        else if (rem.StartsWith("--", StringComparison.Ordinal) && rem.Length > 2 && char.IsWhiteSpace(rem[2]))
        {
            // Bentuk label inline: A -- teks label --> B
            var endArrow = line.IndexOf("-->", index + 2, StringComparison.Ordinal);
            if (endArrow > index + 2)
            {
                var mid = line.AsSpan(index + 2, endArrow - (index + 2));
                if (mid.IndexOfAny(['[', ']', '(', ')', '{', '}', '|']) < 0)
                {
                    arrow = "-->";
                    label = mid.Trim().ToString();
                    advance = (endArrow + 3) - index;
                    return true;
                }
            }
            return false;
        }
        else
        {
            return false;
        }

        // Cek label opsional berformat |label| tepat sesudah operator panah
        var pos = index + advance;
        while (pos < line.Length && char.IsWhiteSpace(line[pos]))
        {
            pos++;
        }

        if (pos < line.Length && line[pos] == '|')
        {
            var closePipe = line.IndexOf('|', pos + 1);
            if (closePipe > pos)
            {
                label = line[(pos + 1)..closePipe].Trim();
                advance = (closePipe + 1) - index;
            }
        }

        return true;
    }

    private static string StripCssComments(string input)
    {
        if (string.IsNullOrEmpty(input) || !input.Contains("/*", StringComparison.Ordinal))
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        var pos = 0;
        while (pos < input.Length)
        {
            var start = input.IndexOf("/*", pos, StringComparison.Ordinal);
            if (start < 0)
            {
                sb.Append(input, pos, input.Length - pos);
                break;
            }

            sb.Append(input, pos, start - pos);
            var end = input.IndexOf("*/", start + 2, StringComparison.Ordinal);
            if (end < 0)
            {
                // Komentar tidak tertutup dibuang agar tidak membocorkan fragmen berbahaya
                break;
            }

            pos = end + 2;
        }

        return sb.ToString();
    }

    private static string F(double v) => double.IsFinite(v) ? v.ToString("0.##", CultureInfo.InvariantCulture) : "0";

    private static string Esc(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        // Buang karakter kontrol XML ilegal (< 0x20 kecuali \t, \r, \n)
        StringBuilder? sb = null;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch < 0x20 && ch is not ('\t' or '\r' or '\n'))
            {
                sb ??= new StringBuilder(text, 0, i, text.Length);
                continue;
            }

            sb?.Append(ch);
        }

        return WebUtility.HtmlEncode(sb is null ? text : sb.ToString());
    }

    private static string Truncate(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || max <= 0) return string.Empty;
        if (s.Length <= max) return s;
        if (max == 1) return "…";

        // Jangan membelah UTF-16 surrogate pair di batas pemotongan
        var cut = max - 1;
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1]))
        {
            cut--;
        }

        return s[..cut] + "…";
    }

    [GeneratedRegex(@"^(?<id>[A-Za-z0-9_\-]+)\s*(?<open>\(\[|\(\(|\{\{|\{|\[|\()(?<label>.+?)(?:\]\)|\)\)|\}\}|\}|\]|\))$", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex NodeShapeRegex();

    [GeneratedRegex(@"^(?:participant|actor)\s+(?<id>[A-Za-z0-9_\-]+)(?:\s+as\s+(?<alias>.+))?$", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex SeqParticipantRegex();

    [GeneratedRegex(@"^(?<from>[A-Za-z0-9_\-]+)\s*(?<arrow>-->>|->>|-->|->)\s*(?<to>[A-Za-z0-9_\-]+)\s*:\s*(?<text>.+)$", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex SeqMessageRegex();

    [GeneratedRegex(@"^""(?<label>[^""]+)""\s*:\s*(?<val>[0-9]+(?:\.[0-9]+)?)$", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex PieSliceRegex();

    [GeneratedRegex(@"^#[A-Za-z_][A-Za-z0-9_:\-\.]*$", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex LocalFragmentIdRegex();

    [GeneratedRegex(@"url\s*\((?<target>[^)]*)\)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex CssUrlCallRegex();

    [GeneratedRegex(@"(?:javascript\s*:|vbscript\s*:|data\s*:|file\s*:|expression\s*\(|@import\b|behavior\s*:|-moz-binding\s*:)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex DangerousValueTokenRegex();

    [GeneratedRegex(@"(?:@import\b|expression\s*\(|javascript\s*:|vbscript\s*:|behavior\s*:|-moz-binding\s*:)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex DangerousStyleKeywordRegex();
}
