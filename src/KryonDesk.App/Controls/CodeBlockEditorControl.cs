using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace KryonDesk.App.Controls;

// Kontrol code block berbasis AvaloniaEdit read-only dengan append O(1), nomor baris, dan syntax highlighting tervirtualisasi
public sealed class CodeBlockEditorControl : UserControl
{
    private const int MaxExpandedLines = 42;
    private const double MaxEditorHeight = 640.0;

    private sealed class SyntaxHighlightColorizer(IBrush defaultFg) : DocumentColorizingTransformer
    {
        private List<List<HighlightToken>>? _lines;

        public void SetLines(List<List<HighlightToken>>? lines) => _lines = lines;

        protected override void ColorizeLine(DocumentLine line)
        {
            var rowIdx = line.LineNumber - 1;
            if (_lines is null || rowIdx < 0 || rowIdx >= _lines.Count)
            {
                return;
            }

            var tokens = _lines[rowIdx];
            var offset = line.Offset;

            foreach (var tok in tokens)
            {
                if (offset >= line.EndOffset)
                {
                    break;
                }

                var len = tok.Text.Length;
                if (len <= 0)
                {
                    continue;
                }

                var endOffset = Math.Min(offset + len, line.EndOffset);
                if (endOffset > offset && (!string.IsNullOrWhiteSpace(tok.ColorHex) || tok.IsBold || tok.IsItalic))
                {
                    var fg = CodeSyntaxHighlighter.GetCachedBrush(tok.ColorHex, defaultFg);
                    var isBold = tok.IsBold;
                    var isItalic = tok.IsItalic;

                    ChangeLinePart(offset, endOffset, element =>
                    {
                        element.TextRunProperties.SetForegroundBrush(fg);
                        if (isBold || isItalic)
                        {
                            var family = element.TextRunProperties.Typeface.FontFamily;
                            var style = isItalic ? FontStyle.Italic : FontStyle.Normal;
                            var weight = isBold ? FontWeight.SemiBold : FontWeight.Normal;
                            element.TextRunProperties.SetTypeface(new Typeface(family, style, weight));
                        }
                    });
                }

                offset = endOffset;
            }
        }
    }

    private readonly TextEditor _editor;
    private readonly SyntaxHighlightColorizer _colorizer;
    private string _currentText = string.Empty;

    public CodeBlockEditorControl(FontFamily mono, double fontSize = 12.0)
    {
        var bg = CodeSyntaxHighlighter.GetCachedBrush("#0d0d10", Brushes.Black);
        var fg = CodeSyntaxHighlighter.GetCachedBrush("#e5e7eb", Brushes.LightGray);
        var lineNumFg = CodeSyntaxHighlighter.GetCachedBrush("#4b4b58", Brushes.Gray);
        var selectionBg = CodeSyntaxHighlighter.GetCachedBrush("#4d3b82f6", Brushes.SteelBlue);

        _colorizer = new SyntaxHighlightColorizer(fg);

        _editor = new TextEditor
        {
            IsReadOnly = true,
            ShowLineNumbers = true,
            WordWrap = false,
            FontFamily = mono,
            FontSize = fontSize,
            Background = bg,
            Foreground = fg,
            LineNumbersForeground = lineNumFg,
            Padding = new Thickness(0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        _editor.Options.EnableHyperlinks = false;
        _editor.Options.EnableEmailHyperlinks = false;
        _editor.Options.HighlightCurrentLine = false;
        _editor.Options.ShowEndOfLine = false;
        _editor.Options.AllowScrollBelowDocument = false;

        // Beri jarak lega antara kolom nomor baris, garis pemisah, dan area teks kode
        foreach (var margin in _editor.TextArea.LeftMargins)
        {
            if (margin is Control ctrl && ctrl.GetType().Name.Contains("LineNumber", StringComparison.OrdinalIgnoreCase))
            {
                ctrl.Margin = new Thickness(0, 0, 8, 0);
            }
        }
        _editor.TextArea.TextView.Margin = new Thickness(12, 0, 12, 0);

        _editor.TextArea.SelectionBrush = selectionBg;
        _editor.TextArea.TextView.LineTransformers.Add(_colorizer);

        // Bungkus dengan Border padding agar viewport kode tidak pernah menempel ke tepi kiri/kanan kotak
        Content = new Border
        {
            Background = bg,
            Padding = new Thickness(12, 10, 14, 10),
            Child = _editor
        };
    }

    public void SetFontFamily(FontFamily mono)
    {
        _editor.FontFamily = mono;
        _editor.TextArea.TextView.Redraw();
    }

    public void SetFontSize(double fontSize)
    {
        _editor.FontSize = fontSize;
        _editor.TextArea.TextView.Redraw();
    }

    public void SetCode(string code, bool autoScrollToEnd)
    {
        code ??= string.Empty;

        // Append O(1) saat streaming bertambah di akhir teks agar AvaloniaEdit tidak me-reset seluruh dokumen
        if (code.Length > _currentText.Length && code.StartsWith(_currentText, StringComparison.Ordinal))
        {
            _editor.Document.Insert(_editor.Document.TextLength, code[_currentText.Length..]);
        }
        else if (!string.Equals(code, _currentText, StringComparison.Ordinal))
        {
            _editor.Document.Text = code;
        }

        _currentText = code;
        UpdateScrollMode(autoScrollToEnd);
    }

    public void SetHighlightedLines(List<List<HighlightToken>>? lines)
    {
        _colorizer.SetLines(lines);
        _editor.TextArea.TextView.Redraw();
    }

    private void UpdateScrollMode(bool autoScrollToEnd)
    {
        var lineCount = Math.Max(1, _editor.Document.LineCount);
        if (lineCount > MaxExpandedLines)
        {
            _editor.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _editor.Height = MaxEditorHeight;
            if (autoScrollToEnd)
            {
                _editor.ScrollToLine(lineCount);
            }
        }
        else
        {
            _editor.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _editor.Height = double.NaN;
        }
    }
}
