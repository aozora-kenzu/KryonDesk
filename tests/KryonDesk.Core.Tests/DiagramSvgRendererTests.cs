using KryonDesk.Core.Markdown;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class DiagramSvgRendererTests
{
    [Fact]
    public void IsPreviewableLanguage_DetectsMermaidSvgAndInlineSvgXml()
    {
        Assert.True(DiagramSvgRenderer.IsPreviewableLanguage("mermaid"));
        Assert.True(DiagramSvgRenderer.IsPreviewableLanguage("svg"));
        Assert.True(DiagramSvgRenderer.IsPreviewableLanguage("xml", "<svg viewBox=\"0 0 100 100\"></svg>"));
        Assert.False(DiagramSvgRenderer.IsPreviewableLanguage("csharp", "Console.WriteLine();"));
    }

    [Fact]
    public void TryRenderToSvg_RendersMermaidFlowchartWithNodesAndLabels()
    {
        const string mermaid = """
            flowchart LR
                A[User Prompt] --> B{Connector Policy}
                B -->|Ask| C([Approval Card])
                B -->|Allow| D((Execute))
            """;

        var ok = DiagramSvgRenderer.TryRenderToSvg("mermaid", mermaid, out var svg, out var err);

        Assert.True(ok, err);
        Assert.Contains("<svg", svg);
        Assert.Contains("User Prompt", svg);
        Assert.Contains("Connector Policy", svg);
        Assert.Contains("Approval Card", svg);
        Assert.Contains("Execute", svg);
        Assert.Contains("Ask", svg);
        Assert.Contains("<polygon", svg); // diamond + arrowheads
        Assert.Contains("<circle", svg);  // circle node
    }

    [Fact]
    public void TryRenderToSvg_RendersMermaidSequenceDiagram()
    {
        const string mermaid = """
            sequenceDiagram
                participant U as User
                participant K as KryonDesk
                U->>K: Send prompt
                K-->>U: Stream reply
            """;

        var ok = DiagramSvgRenderer.TryRenderToSvg("mermaid", mermaid, out var svg, out var err);

        Assert.True(ok, err);
        Assert.Contains("<svg", svg);
        Assert.Contains("User", svg);
        Assert.Contains("KryonDesk", svg);
        Assert.Contains("Send prompt", svg);
        Assert.Contains("Stream reply", svg);
    }

    [Fact]
    public void TryRenderToSvg_RendersMermaidPieChart()
    {
        const string mermaid = """
            pie title Token Breakdown
                "Input" : 60
                "Output" : 40
            """;

        var ok = DiagramSvgRenderer.TryRenderToSvg("mermaid", mermaid, out var svg, out var err);

        Assert.True(ok, err);
        Assert.Contains("Token Breakdown", svg);
        Assert.Contains("Input (60%)", svg);
        Assert.Contains("Output (40%)", svg);
    }

    [Fact]
    public void TryRenderToSvg_SanitizesRawSvgScriptsAndEventHandlers()
    {
        const string unsafeSvg = "<svg viewBox=\"0 0 100 100\"><script>alert(1)</script><rect x=\"10\" y=\"10\" width=\"50\" height=\"50\" onclick=\"evil()\" fill=\"#3b82f6\" /></svg>";

        var ok = DiagramSvgRenderer.TryRenderToSvg("svg", unsafeSvg, out var svg, out var err);

        Assert.True(ok, err);
        Assert.DoesNotContain("script", svg, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", svg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<rect", svg);
    }
}
