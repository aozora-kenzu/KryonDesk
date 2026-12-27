using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KryonDesk.App.Services;
using KryonDesk.Core.Markdown;

namespace KryonDesk.App.Controls.Markdown;

internal sealed class CodeBlockState
{
    public string LatestCodeText { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;
    public int HighlightVersion { get; set; }
    public bool HighlightCompleted { get; set; }
    public bool HighlightInFlight { get; set; }
    public bool IsPreviewable { get; set; }
    public bool UserToggledView { get; set; }
    public bool IsPreviewMode { get; set; }
    public string LastRenderedSvg { get; set; } = string.Empty;
    public Action<bool>? ApplyPreviewMode { get; set; }
    public Action? RefreshDiagramPreview { get; set; }
}

// Renderer khusus blok kode (AvaloniaEdit read-only, tombol Wrap/Copy, dan pratinjau diagram/SVG)
internal static class MarkdownCodeBlockRenderer
{
    public static (Border Visual, CodeBlockEditorControl CodeEditor, CodeBlockState State) CreateCodeBlock(
        Control owner,
        MdBlock block,
        FontFamily mono,
        double baseSize,
        bool isStreaming)
    {
        var isPreviewable = DiagramSvgRenderer.IsPreviewableLanguage(block.Language, block.Text);
        var state = new CodeBlockState
        {
            LatestCodeText = block.Text,
            Language = block.Language ?? string.Empty,
            IsPreviewable = isPreviewable
        };

        var codeEditor = new CodeBlockEditorControl(mono, Math.Max(10.0, baseSize - 1.0));
        codeEditor.SetCode(block.Text, autoScrollToEnd: isStreaming);

        // Tombol Wrap untuk membungkus command/baris panjang langsung tanpa horizontal scroll
        var wrapText = new TextBlock { Text = "Wrap", FontFamily = mono, FontSize = 11, Foreground = MarkdownInlineEngine.BrushHex("#9a9aa6") };
        var wrapBtn = new Button
        {
            Padding = new Thickness(8, 3),
            CornerRadius = new CornerRadius(6),
            Content = wrapText
        };
        ToolTip.SetTip(wrapBtn, "Toggle word wrap for long lines");
        AutomationProperties.SetName(wrapBtn, "Toggle code word wrap");
        wrapBtn.Click += (_, _) =>
        {
            var next = !codeEditor.IsWordWrapEnabled;
            codeEditor.SetWordWrap(next);
            wrapText.Foreground = MarkdownInlineEngine.BrushHex(next ? "#60a5fa" : "#9a9aa6");
            wrapText.Text = next ? "Wrapped" : "Wrap";
        };

        var copyText = new TextBlock { Text = "Copy", FontFamily = mono, FontSize = 11, Foreground = MarkdownInlineEngine.BrushHex("#9a9aa6") };
        var copyBtn = new Button
        {
            Padding = new Thickness(8, 3),
            CornerRadius = new CornerRadius(6),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new SvgIcon { IconName = "copy", Width = 12, Height = 12, Foreground = MarkdownInlineEngine.BrushHex("#9a9aa6") },
                    copyText
                }
            }
        };
        ToolTip.SetTip(copyBtn, "Copy code block");
        AutomationProperties.SetName(copyBtn, "Copy code block");
        copyBtn.Click += async (_, _) =>
        {
            try
            {
                var top = TopLevel.GetTopLevel(owner);
                if (top?.Clipboard is not null)
                {
                    await top.Clipboard.SetTextAsync(state.LatestCodeText);
                    copyText.Text = "Copied";
                    await Task.Delay(1400);
                    copyText.Text = "Copy";
                }
            }
            catch
            {
                // Abaikan error akses clipboard OS yang sedang dikunci aplikasi lain
            }
        };

        var rightActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6
        };

        Control bodyControl = codeEditor;

        if (isPreviewable)
        {
            var diagramControl = new SvgDiagramPreviewControl
            {
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var previewErrorText = new TextBlock
            {
                FontFamily = mono,
                FontSize = 11,
                Foreground = MarkdownInlineEngine.BrushHex("#f87171"),
                TextWrapping = TextWrapping.Wrap,
                IsVisible = false,
                Margin = new Thickness(12, 10)
            };
            var previewContainer = new Border
            {
                Background = MarkdownInlineEngine.BrushHex("#09090d"),
                Padding = new Thickness(10),
                IsVisible = false,
                Child = new StackPanel
                {
                    Children = { diagramControl, previewErrorText }
                }
            };

            var toggleText = new TextBlock { Text = "Preview", FontFamily = mono, FontSize = 11, Foreground = MarkdownInlineEngine.BrushHex("#60a5fa") };
            var toggleIcon = new SvgIcon { IconName = "eye", Width = 12, Height = 12, Foreground = MarkdownInlineEngine.BrushHex("#60a5fa") };
            var toggleBtn = new Button
            {
                Padding = new Thickness(8, 3),
                CornerRadius = new CornerRadius(6),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children = { toggleIcon, toggleText }
                }
            };
            AutomationProperties.SetName(toggleBtn, "Toggle diagram preview");

            var copySvgText = new TextBlock { Text = "SVG", FontFamily = mono, FontSize = 11, Foreground = MarkdownInlineEngine.BrushHex("#9a9aa6") };
            var copySvgBtn = new Button
            {
                Padding = new Thickness(8, 3),
                CornerRadius = new CornerRadius(6),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new SvgIcon { IconName = "code", Width = 12, Height = 12, Foreground = MarkdownInlineEngine.BrushHex("#9a9aa6") },
                        copySvgText
                    }
                }
            };
            AutomationProperties.SetName(copySvgBtn, "Copy diagram SVG");

            void RefreshPreview()
            {
                if (DiagramSvgRenderer.TryRenderToSvg(state.Language, state.LatestCodeText, out var svg, out var err))
                {
                    state.LastRenderedSvg = svg;
                    diagramControl.SvgMarkup = svg;
                    diagramControl.IsVisible = true;
                    previewErrorText.IsVisible = false;
                }
                else
                {
                    state.LastRenderedSvg = string.Empty;
                    diagramControl.IsVisible = false;
                    previewErrorText.Text = err ?? "Unable to render diagram preview.";
                    previewErrorText.IsVisible = true;
                }
            }

            void SetPreviewMode(bool showPreview)
            {
                state.IsPreviewMode = showPreview;
                if (showPreview)
                {
                    RefreshPreview();
                }
                previewContainer.IsVisible = showPreview;
                codeEditor.IsVisible = !showPreview;
                wrapBtn.IsVisible = !showPreview;
                toggleText.Text = showPreview ? "Code" : "Preview";
                toggleIcon.IconName = showPreview ? "code" : "eye";
            }

            state.RefreshDiagramPreview = RefreshPreview;
            state.ApplyPreviewMode = SetPreviewMode;

            toggleBtn.Click += (_, _) =>
            {
                state.UserToggledView = true;
                SetPreviewMode(!state.IsPreviewMode);
            };

            copySvgBtn.Click += async (_, _) =>
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(state.LastRenderedSvg))
                    {
                        RefreshPreview();
                    }
                    var top = TopLevel.GetTopLevel(owner);
                    if (top?.Clipboard is not null && !string.IsNullOrWhiteSpace(state.LastRenderedSvg))
                    {
                        await top.Clipboard.SetTextAsync(state.LastRenderedSvg);
                        copySvgText.Text = "Copied";
                        await Task.Delay(1400);
                        copySvgText.Text = "SVG";
                    }
                }
                catch { }
            };

            rightActions.Children.Add(toggleBtn);
            rightActions.Children.Add(copySvgBtn);

            bodyControl = new Grid
            {
                Children = { codeEditor, previewContainer }
            };

            if (!isStreaming)
            {
                SetPreviewMode(true);
            }
        }

        rightActions.Children.Add(wrapBtn);
        rightActions.Children.Add(copyBtn);

        var header = new DockPanel
        {
            Margin = new Thickness(12, 6, 8, 6),
            Children = { rightActions }
        };
        DockPanel.SetDock(rightActions, Dock.Right);
        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(block.Language) ? "code" : block.Language,
            FontFamily = mono,
            FontSize = 11,
            Foreground = MarkdownInlineEngine.BrushHex("#71717a"),
            VerticalAlignment = VerticalAlignment.Center
        });

        var border = new Border
        {
            Margin = new Thickness(0, 2, 0, 2),
            Background = AppChatAppearanceManager.CodeBlockBgBrush,
            BorderBrush = MarkdownInlineEngine.BrushHex("#24242a"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = new StackPanel
            {
                Children =
                {
                    header,
                    new Border { Height = 1, Background = MarkdownInlineEngine.BrushHex("#1f1f26") },
                    bodyControl
                }
            }
        };

        return (border, codeEditor, state);
    }

    public static void TryHighlightCodeBlock(
        Control owner,
        CodeBlockEditorControl? codeEditor,
        CodeBlockState? state,
        string language,
        CancellationToken detachCt,
        bool isStreaming,
        bool isLastRootBlock)
    {
        if (codeEditor is null || state is null) return;
        var codeText = state.LatestCodeText;

        if (CodeSyntaxHighlighter.TryGetCachedHighlight(codeText, language, out var cached) &&
            cached is { Count: > 0 })
        {
            codeEditor.SetHighlightedLines(cached);
            state.HighlightCompleted = true;
            state.HighlightInFlight = false;
            return;
        }

        var shouldHighlightAsync = !string.IsNullOrWhiteSpace(language) && (!isStreaming || !isLastRootBlock);
        if (!shouldHighlightAsync || state.HighlightInFlight)
        {
            return;
        }

        var expectedVersion = state.HighlightVersion;
        state.HighlightInFlight = true;
        _ = HighlightCodeBlockAsync(owner, codeEditor, state, codeText, language, expectedVersion, detachCt);
    }

    private static async Task HighlightCodeBlockAsync(
        Control owner,
        CodeBlockEditorControl codeEditor,
        CodeBlockState state,
        string codeText,
        string language,
        int expectedHighlightVersion,
        CancellationToken ct)
    {
        List<List<HighlightToken>>? highlighted = null;
        try
        {
            highlighted = await Task.Run(
                () => CodeSyntaxHighlighter.HighlightCode(codeText, language),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Dibatalkan saat blok dilepas atau versi kode berubah; state direset di blok finally pada UI thread
        }
        catch
        {
            // Abaikan error syntax highlighter; state tetap direset dengan aman di blok finally pada UI thread
        }
        finally
        {
            var result = highlighted;
            void ApplyOrResetOnUiThread()
            {
                if (state.HighlightVersion != expectedHighlightVersion)
                {
                    return;
                }

                state.HighlightInFlight = false;

                if (ct.IsCancellationRequested ||
                    result is null ||
                    result.Count == 0 ||
                    !owner.IsAttachedToVisualTree())
                {
                    return;
                }

                codeEditor.SetHighlightedLines(result);
                state.HighlightCompleted = true;
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                ApplyOrResetOnUiThread();
            }
            else
            {
                Dispatcher.UIThread.Post(ApplyOrResetOnUiThread, DispatcherPriority.Background);
            }
        }
    }
}
