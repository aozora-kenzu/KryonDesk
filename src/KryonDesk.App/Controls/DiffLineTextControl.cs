using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using KryonDesk.App.ViewModels;

namespace KryonDesk.App.Controls;

// Kontrol baris diff yang merender penyorotan per kata (DiffPlex) atau syntax highlighting baris konteks (TextMateSharp)
public sealed class DiffLineTextControl : SelectableTextBlock
{
    public static readonly StyledProperty<DiffLineViewModel?> LineProperty =
        AvaloniaProperty.Register<DiffLineTextControl, DiffLineViewModel?>(nameof(Line));

    public DiffLineViewModel? Line
    {
        get => GetValue(LineProperty);
        set => SetValue(LineProperty, value);
    }

    static DiffLineTextControl()
    {
        LineProperty.Changed.AddClassHandler<DiffLineTextControl>((control, _) => control.RebuildInlines());
    }

    private void RebuildInlines()
    {
        Inlines?.Clear();
        var line = Line;
        if (line is null)
        {
            Text = string.Empty;
            return;
        }

        var inlines = Inlines ??= [];
        var baseFg = SolidColorBrush.Parse(line.ForegroundHex);
        var emphBg = line.EmphasisBackgroundHex == "Transparent"
            ? null
            : SolidColorBrush.Parse(line.EmphasisBackgroundHex);

        if (!string.IsNullOrEmpty(line.Prefix))
        {
            inlines.Add(new Run(line.Prefix) { Foreground = baseFg });
        }

        if (line.SyntaxTokens is { Count: > 0 })
        {
            foreach (var tok in line.SyntaxTokens)
            {
                var fg = !string.IsNullOrWhiteSpace(tok.ColorHex) ? TryParseBrush(tok.ColorHex, baseFg) : baseFg;
                inlines.Add(new Run(tok.Text)
                {
                    Foreground = fg,
                    FontWeight = tok.IsBold ? FontWeight.SemiBold : FontWeight.Normal,
                    FontStyle = tok.IsItalic ? FontStyle.Italic : FontStyle.Normal
                });
            }
            return;
        }

        if (line.Spans is { Count: > 0 })
        {
            foreach (var span in line.Spans)
            {
                inlines.Add(new Run(span.Text)
                {
                    Foreground = baseFg,
                    Background = span.IsEmphasized ? emphBg : null
                });
            }
            return;
        }

        inlines.Add(new Run(line.Text) { Foreground = baseFg });
    }

    private static IBrush TryParseBrush(string hex, IBrush fallback)
    {
        try { return SolidColorBrush.Parse(hex); }
        catch { return fallback; }
    }
}
