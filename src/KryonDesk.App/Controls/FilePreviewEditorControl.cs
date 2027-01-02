using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using KryonDesk.App.Services;

namespace KryonDesk.App.Controls;

public sealed record FileQuotePayload(string FilePath, int StartLine, int EndLine, string SelectedText);

// Viewer file kode read-only di Right Side Panel berbasis AvaloniaEdit + TextMateSharp + auto-block baris (#L10-L20) + Quote Ctrl+L
public sealed class FilePreviewEditorControl : UserControl
{
    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<FilePreviewEditorControl, string>(
            nameof(Text),
            defaultValue: string.Empty,
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<string> FilePathProperty =
        AvaloniaProperty.Register<FilePreviewEditorControl, string>(nameof(FilePath), defaultValue: string.Empty);

    public static readonly StyledProperty<int?> HighlightStartLineProperty =
        AvaloniaProperty.Register<FilePreviewEditorControl, int?>(nameof(HighlightStartLine));

    public static readonly StyledProperty<int?> HighlightEndLineProperty =
        AvaloniaProperty.Register<FilePreviewEditorControl, int?>(nameof(HighlightEndLine));

    public static readonly StyledProperty<int> ScrollTriggerVersionProperty =
        AvaloniaProperty.Register<FilePreviewEditorControl, int>(nameof(ScrollTriggerVersion));

    public static readonly StyledProperty<bool> WordWrapProperty =
        AvaloniaProperty.Register<FilePreviewEditorControl, bool>(nameof(WordWrap));

    public static readonly StyledProperty<bool> IsReadOnlyProperty =
        AvaloniaProperty.Register<FilePreviewEditorControl, bool>(nameof(IsReadOnly), defaultValue: true);

    public static readonly StyledProperty<ICommand?> SaveCommandProperty =
        AvaloniaProperty.Register<FilePreviewEditorControl, ICommand?>(nameof(SaveCommand));

    public static readonly StyledProperty<ICommand?> QuoteSelectionCommandProperty =
        AvaloniaProperty.Register<FilePreviewEditorControl, ICommand?>(nameof(QuoteSelectionCommand));

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string FilePath
    {
        get => GetValue(FilePathProperty);
        set => SetValue(FilePathProperty, value);
    }

    public int? HighlightStartLine
    {
        get => GetValue(HighlightStartLineProperty);
        set => SetValue(HighlightStartLineProperty, value);
    }

    public int? HighlightEndLine
    {
        get => GetValue(HighlightEndLineProperty);
        set => SetValue(HighlightEndLineProperty, value);
    }

    public int ScrollTriggerVersion
    {
        get => GetValue(ScrollTriggerVersionProperty);
        set => SetValue(ScrollTriggerVersionProperty, value);
    }

    public bool WordWrap
    {
        get => GetValue(WordWrapProperty);
        set => SetValue(WordWrapProperty, value);
    }

    public bool IsReadOnly
    {
        get => GetValue(IsReadOnlyProperty);
        set => SetValue(IsReadOnlyProperty, value);
    }

    public ICommand? SaveCommand
    {
        get => GetValue(SaveCommandProperty);
        set => SetValue(SaveCommandProperty, value);
    }

    public ICommand? QuoteSelectionCommand
    {
        get => GetValue(QuoteSelectionCommandProperty);
        set => SetValue(QuoteSelectionCommandProperty, value);
    }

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

    private sealed class HighlightLineRangeRenderer : IBackgroundRenderer
    {
        private static readonly IBrush RangeBgBrush = new ImmutableSolidColorBrush(Color.Parse("#3d3b82f6"));
        private static readonly IBrush RangeAccentBrush = new ImmutableSolidColorBrush(Color.Parse("#60a5fa"));

        public int? StartLine { get; set; }
        public int? EndLine { get; set; }

        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            if (StartLine is not { } start || start < 1)
            {
                return;
            }

            var end = EndLine is { } e && e >= start ? e : start;
            if (!textView.VisualLinesValid || textView.VisualLines.Count == 0)
            {
                return;
            }

            var viewWidth = Math.Max(textView.Bounds.Width, textView.ScrollOffset.X + textView.Bounds.Width);
            foreach (var visualLine in textView.VisualLines)
            {
                var lineNum = visualLine.FirstDocumentLine.LineNumber;
                if (lineNum < start || lineNum > end)
                {
                    continue;
                }

                var y = visualLine.VisualTop - textView.VerticalOffset;
                var h = visualLine.Height;
                drawingContext.DrawRectangle(RangeBgBrush, null, new Rect(0, y, viewWidth, h));
                drawingContext.DrawRectangle(RangeAccentBrush, null, new Rect(0, y, 3.0, h));
            }
        }
    }

    private readonly TextEditor _editor;
    private readonly SyntaxHighlightColorizer _colorizer;
    private readonly HighlightLineRangeRenderer _rangeRenderer;
    private readonly Border _quoteFloatingBar;
    private long _highlightVersion;
    private long _scrollVersion;
    private string _appliedText = string.Empty;
    private string _appliedFilePath = string.Empty;
    private bool _fontSubscribed;
    private bool _isApplyingFromProperty;
    private bool _isSyncingFromEditor;
    private bool _pendingContentApply;
    private DispatcherTimer? _editHighlightDebounce;

    static FilePreviewEditorControl()
    {
        TextProperty.Changed.AddClassHandler<FilePreviewEditorControl>((ctrl, _) => ctrl.ApplyContentAndHighlight());
        FilePathProperty.Changed.AddClassHandler<FilePreviewEditorControl>((ctrl, _) => ctrl.ApplyContentAndHighlight());
        HighlightStartLineProperty.Changed.AddClassHandler<FilePreviewEditorControl>((ctrl, _) =>
        {
            ctrl.ApplyHighlightRange();
            if (ctrl.IsVisible && ctrl.HighlightStartLine is >= 1)
            {
                ctrl.ScrollToHighlightedLine();
            }
        });
        HighlightEndLineProperty.Changed.AddClassHandler<FilePreviewEditorControl>((ctrl, _) => ctrl.ApplyHighlightRange());
        ScrollTriggerVersionProperty.Changed.AddClassHandler<FilePreviewEditorControl>((ctrl, _) => ctrl.ScrollToHighlightedLine());
        IsVisibleProperty.Changed.AddClassHandler<FilePreviewEditorControl>((ctrl, e) =>
        {
            if (e.NewValue is true && ctrl._pendingContentApply)
            {
                ctrl._pendingContentApply = false;
                ctrl.ApplyContentAndHighlight();
            }
        });
        WordWrapProperty.Changed.AddClassHandler<FilePreviewEditorControl>((ctrl, e) =>
        {
            if (e.NewValue is bool wrap)
            {
                ctrl._editor.WordWrap = wrap;
            }
        });
        IsReadOnlyProperty.Changed.AddClassHandler<FilePreviewEditorControl>((ctrl, e) =>
        {
            if (e.NewValue is bool isReadOnly)
            {
                ctrl._editor.IsReadOnly = isReadOnly;
                ctrl._editor.Options.HighlightCurrentLine = !isReadOnly;
            }
        });
    }

    public FilePreviewEditorControl()
    {
        var bg = CodeSyntaxHighlighter.GetCachedBrush("#09090c", Brushes.Black);
        var fg = CodeSyntaxHighlighter.GetCachedBrush("#e5e7eb", Brushes.LightGray);
        var lineNumFg = CodeSyntaxHighlighter.GetCachedBrush("#52525b", Brushes.Gray);
        var selectionBg = CodeSyntaxHighlighter.GetCachedBrush("#593b82f6", Brushes.SteelBlue);

        _colorizer = new SyntaxHighlightColorizer(fg);
        _rangeRenderer = new HighlightLineRangeRenderer();

        _editor = new TextEditor
        {
            IsReadOnly = true,
            ShowLineNumbers = true,
            WordWrap = false,
            FontFamily = AppFontManager.CurrentFontFamily,
            FontSize = 12,
            Background = bg,
            Foreground = fg,
            LineNumbersForeground = lineNumFg,
            Padding = new Thickness(0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        _editor.Options.EnableHyperlinks = false;
        _editor.Options.EnableEmailHyperlinks = false;
        _editor.Options.HighlightCurrentLine = false;
        _editor.Options.ShowEndOfLine = false;
        _editor.Options.AllowScrollBelowDocument = true;

        foreach (var margin in _editor.TextArea.LeftMargins)
        {
            if (margin is Control ctrl && ctrl.GetType().Name.Contains("LineNumber", StringComparison.OrdinalIgnoreCase))
            {
                ctrl.Margin = new Thickness(0, 0, 10, 0);
            }
        }
        _editor.TextArea.TextView.Margin = new Thickness(10, 0, 14, 0);
        _editor.TextArea.SelectionBrush = selectionBg;
        _editor.TextArea.TextView.LineTransformers.Add(_colorizer);
        _editor.TextArea.TextView.BackgroundRenderers.Add(_rangeRenderer);
        _editor.TextArea.SelectionChanged += (_, _) => UpdateQuoteFloatingVisibility();
        _editor.TextChanged += OnEditorTextChanged;
        _editor.AddHandler(KeyDownEvent, OnEditorKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        var quoteButton = new Button
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 5),
            CornerRadius = new CornerRadius(6),
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Quote",
                        FontSize = 11.5,
                        FontWeight = FontWeight.Medium,
                        Foreground = CodeSyntaxHighlighter.GetCachedBrush("#f3f4f6", Brushes.White),
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    new TextBlock
                    {
                        Text = "Ctrl+L",
                        FontSize = 10.5,
                        Foreground = CodeSyntaxHighlighter.GetCachedBrush("#9a9aa6", Brushes.Gray),
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            }
        };
        quoteButton.Click += (_, _) => ExecuteQuoteSelection();

        _quoteFloatingBar = new Border
        {
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 18, 16),
            Background = CodeSyntaxHighlighter.GetCachedBrush("#16161e", Brushes.Black),
            BorderBrush = CodeSyntaxHighlighter.GetCachedBrush("#2f2f3d", Brushes.Gray),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Child = quoteButton
        };

        var root = new Grid
        {
            Children =
            {
                new Border
                {
                    Background = bg,
                    Padding = new Thickness(6, 6, 0, 0),
                    Child = _editor
                },
                _quoteFloatingBar
            }
        };
        Content = root;
    }

    private void UpdateQuoteFloatingVisibility()
    {
        var hasSelection = !_editor.TextArea.Selection.IsEmpty && _editor.SelectionLength > 0;
        _quoteFloatingBar.IsVisible = hasSelection && !string.IsNullOrWhiteSpace(FilePath);
    }

    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        if (_isApplyingFromProperty || IsReadOnly)
        {
            return;
        }

        _isSyncingFromEditor = true;
        try
        {
            _appliedText = _editor.Document.Text;
            SetCurrentValue(TextProperty, _appliedText);
        }
        finally
        {
            _isSyncingFromEditor = false;
        }

        ScheduleDebouncedHighlight();
    }

    private void ScheduleDebouncedHighlight()
    {
        if (_editHighlightDebounce is null)
        {
            _editHighlightDebounce = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(220)
            };
            _editHighlightDebounce.Tick += (_, _) =>
            {
                _editHighlightDebounce.Stop();
                TriggerAsyncHighlight(_appliedText, _appliedFilePath);
            };
        }

        _editHighlightDebounce.Stop();
        _editHighlightDebounce.Start();
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control) && !IsReadOnly)
        {
            e.Handled = true;
            if (SaveCommand is { } saveCmd && saveCmd.CanExecute(null))
            {
                saveCmd.Execute(null);
            }
            return;
        }

        if (e.Key == Key.L && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (!_editor.TextArea.Selection.IsEmpty && _editor.SelectionLength > 0)
            {
                e.Handled = true;
                ExecuteQuoteSelection();
            }
        }
    }

    private void ExecuteQuoteSelection()
    {
        var cmd = QuoteSelectionCommand;
        if (cmd is null || string.IsNullOrWhiteSpace(FilePath) || _editor.Document.LineCount <= 0)
        {
            return;
        }

        var selStart = Math.Clamp(_editor.SelectionStart, 0, _editor.Document.TextLength);
        var selLen = Math.Clamp(_editor.SelectionLength, 0, _editor.Document.TextLength - selStart);
        if (selLen <= 0)
        {
            return;
        }

        var startLine = _editor.Document.GetLineByOffset(selStart).LineNumber;
        var endOffset = Math.Max(selStart, selStart + selLen - 1);
        var endLine = _editor.Document.GetLineByOffset(endOffset).LineNumber;
        var selectedText = _editor.Document.GetText(selStart, selLen);

        var payload = new FileQuotePayload(FilePath, startLine, endLine, selectedText);
        if (cmd.CanExecute(payload))
        {
            cmd.Execute(payload);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_fontSubscribed)
        {
            AppFontManager.FontChanged += OnAppFontChanged;
            _fontSubscribed = true;
        }
        _editor.FontFamily = AppFontManager.CurrentFontFamily;
        ScrollToHighlightedLine();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _editHighlightDebounce?.Stop();
        if (_fontSubscribed)
        {
            AppFontManager.FontChanged -= OnAppFontChanged;
            _fontSubscribed = false;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAppFontChanged(FontFamily nextFont)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _editor.FontFamily = nextFont;
            _editor.TextArea.TextView.Redraw();
        });
    }

    private void ApplyContentAndHighlight()
    {
        if (_isSyncingFromEditor)
        {
            return;
        }

        // Tunda sinkronisasi & syntax highlight pada instance editor yang tersembunyi (Side Panel vs Full Editor)
        if (!IsVisible)
        {
            _pendingContentApply = true;
            return;
        }

        _pendingContentApply = false;
        var text = Text ?? string.Empty;
        var path = FilePath ?? string.Empty;
        var textChanged = !string.Equals(_appliedText, text, StringComparison.Ordinal);
        var pathChanged = !string.Equals(_appliedFilePath, path, StringComparison.OrdinalIgnoreCase);

        if (!textChanged && !pathChanged)
        {
            return;
        }

        _appliedText = text;
        _appliedFilePath = path;

        if (textChanged)
        {
            _colorizer.SetLines(null);
            _isApplyingFromProperty = true;
            try
            {
                _editor.Document.Text = text;
            }
            finally
            {
                _isApplyingFromProperty = false;
            }
        }

        ApplyHighlightRange();
        ScrollToHighlightedLine();
        TriggerAsyncHighlight(text, path);
    }

    private void TriggerAsyncHighlight(string text, string path)
    {
        if (string.IsNullOrEmpty(text))
        {
            _colorizer.SetLines(null);
            _editor.TextArea.TextView.Redraw();
            return;
        }

        var version = Interlocked.Increment(ref _highlightVersion);
        var fileNameOrPath = path;
        _ = Task.Run(() =>
        {
            List<List<HighlightToken>>? highlighted = null;
            try
            {
                highlighted = CodeSyntaxHighlighter.HighlightCode(text, fileNameOrPath);
            }
            catch
            {
                // Jangan ganggu tampilan preview bila grammar tidak tersedia/gagal parse
            }

            if (Volatile.Read(ref _highlightVersion) != version)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (Volatile.Read(ref _highlightVersion) != version)
                {
                    return;
                }

                _colorizer.SetLines(highlighted);
                _editor.TextArea.TextView.Redraw();
            }, DispatcherPriority.Background);
        });
    }

    private void ApplyHighlightRange()
    {
        _rangeRenderer.StartLine = HighlightStartLine;
        _rangeRenderer.EndLine = HighlightEndLine ?? HighlightStartLine;
        _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
    }

    private void ScrollToHighlightedLine()
    {
        if (!IsVisible || HighlightStartLine is not { } initialLine || initialLine < 1 || _editor.Document.LineCount <= 0)
        {
            return;
        }

        var scrollVer = Interlocked.Increment(ref _scrollVersion);
        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _scrollVersion) != scrollVer || !IsVisible) return;
            // Baca HighlightStartLine/EndLine terbaru di dalam callback agar tab switch tidak memakai nomor baris tab lama
            if (HighlightStartLine is not { } line || line < 1) return;

            var doc = _editor.Document;
            if (doc.LineCount <= 0) return;

            var safeStart = Math.Clamp(line, 1, doc.LineCount);
            var rawEnd = HighlightEndLine is { } e && e >= safeStart ? e : safeStart;
            var safeEnd = Math.Clamp(rawEnd, safeStart, doc.LineCount);

            // Auto-block baris target agar langsung siap Ctrl+C atau Quote (Ctrl+L)
            var startOffset = doc.GetLineByNumber(safeStart).Offset;
            var endOffset = doc.GetLineByNumber(safeEnd).EndOffset;
            _editor.Select(startOffset, Math.Max(0, endOffset - startOffset));

            // Auto-center posisi blok baris di tengah area pandang editor
            try
            {
                var textView = _editor.TextArea.TextView;
                textView.EnsureVisualLines();
                var top = textView.GetVisualTopByDocumentLine(safeStart);
                var viewportHeight = _editor.Bounds.Height;
                if (viewportHeight > 40)
                {
                    var targetOffset = Math.Max(0, top - (viewportHeight * 0.42));
                    _editor.ScrollToVerticalOffset(targetOffset);
                }
                else
                {
                    _editor.ScrollTo(safeStart, 1);
                }
            }
            catch
            {
                _editor.ScrollTo(safeStart, 1);
            }

            _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
            UpdateQuoteFloatingVisibility();
        }, DispatcherPriority.Loaded);
    }
}
