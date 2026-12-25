using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Markdown;

namespace KryonDesk.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public ObservableCollection<OpenedFileTabViewModel> OpenedFileTabs { get; } = [];

    [ObservableProperty] private OpenedFileTabViewModel? _selectedOpenedFile;
    [ObservableProperty] private bool _fileViewerWordWrap;

    public bool IsFilesTab => RightPanelTab == "Files";
    public bool HasOpenedFiles => OpenedFileTabs.Count > 0;
    public IBrush FilesTabForeground => IsFilesTab ? SolidColorBrush.Parse("#f3f4f6") : SolidColorBrush.Parse("#9a9aa6");
    public IBrush FilesTabBackground => IsFilesTab ? SolidColorBrush.Parse("#1c1c24") : Brushes.Transparent;

    partial void OnSelectedOpenedFileChanged(OpenedFileTabViewModel? value)
    {
        foreach (var tab in OpenedFileTabs)
        {
            tab.IsActive = ReferenceEquals(tab, value);
        }
        OnPropertyChanged(nameof(HasOpenedFiles));
    }

    public void OpenLocalFileInSidePanel(string localPath, int? startLine = null, int? endLine = null)
    {
        if (string.IsNullOrWhiteSpace(localPath))
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(localPath);
        }
        catch (Exception ex)
        {
            _log.Warn("UI", $"Blocked invalid local file link '{localPath}': {ex.Message}");
            ShowToast("Invalid file path.", "warn");
            return;
        }

        var isFile = File.Exists(fullPath);
        var isDir = !isFile && Directory.Exists(fullPath);
        if (!isFile && !isDir)
        {
            ShowToast("File not found on disk.", "warn");
            return;
        }

        // Security boundary guard yang sama: tolak file di luar workspace/proyek/folder aplikasi/data
        if (!IsPathInsideAnyTrustedRoot(fullPath))
        {
            _log.Warn("Security", $"Blocked opening file outside workspace folders: {fullPath}");
            ShowToast("Blocked opening file outside workspace folders.", "warn");
            return;
        }

        if (isDir)
        {
            OpenLocalFileInEditor(fullPath, null, null);
            return;
        }

        if (!LocalFilePreviewHelper.TryReadTextPreview(fullPath, out var content, out var statusNote, out var isBinary))
        {
            ShowToast(statusNote, "warn");
            return;
        }

        var safeStart = startLine is >= 1 ? startLine : null;
        var safeEnd = safeStart.HasValue
            ? (endLine is >= 1 && endLine >= safeStart ? endLine : safeStart)
            : null;

        var existing = OpenedFileTabs.FirstOrDefault(t =>
            t.FullPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            existing.Content = content;
            existing.StatusNote = statusNote;
            existing.IsBinary = isBinary;
            existing.HighlightStartLine = safeStart;
            existing.HighlightEndLine = safeEnd;
            existing.ScrollTriggerVersion++;
            SelectedOpenedFile = existing;
        }
        else
        {
            var workspaceRoot = _activeConversation?.WorktreePath ?? SelectedProject?.LocalPath;
            var breadcrumb = LocalFilePreviewHelper.FormatBreadcrumb(fullPath, workspaceRoot);
            var badge = FileTypeBadgeHelper.Resolve(fullPath);

            var tab = new OpenedFileTabViewModel(fullPath, breadcrumb, badge.Glyph, badge.ColorHex)
            {
                Content = content,
                StatusNote = statusNote,
                IsBinary = isBinary,
                HighlightStartLine = safeStart,
                HighlightEndLine = safeEnd,
                ScrollTriggerVersion = 1
            };
            OpenedFileTabs.Add(tab);
            SelectedOpenedFile = tab;
        }

        OnPropertyChanged(nameof(HasOpenedFiles));

        RightPanelTab = "Files";
        IsRightPanelVisible = true;
        if (RightPanelWidth < 500)
        {
            RightPanelWidth = 520;
            _settings.RightPanelWidth = 520;
        }
        _settings.RightPanelVisible = true;
        _store.SaveSettings(_settings);
    }

    [RelayCommand]
    private void SelectOpenedFileTab(OpenedFileTabViewModel? tab)
    {
        if (tab is null) return;
        SelectedOpenedFile = tab;
    }

    [RelayCommand]
    private void CloseOpenedFileTab(OpenedFileTabViewModel? tab)
    {
        if (tab is null) return;
        var idx = OpenedFileTabs.IndexOf(tab);
        if (idx < 0) return;

        var wasSelected = ReferenceEquals(SelectedOpenedFile, tab);
        OpenedFileTabs.RemoveAt(idx);

        if (wasSelected)
        {
            if (OpenedFileTabs.Count == 0)
            {
                SelectedOpenedFile = null;
            }
            else
            {
                var nextIdx = Math.Clamp(idx, 0, OpenedFileTabs.Count - 1);
                SelectedOpenedFile = OpenedFileTabs[nextIdx];
            }
        }

        OnPropertyChanged(nameof(HasOpenedFiles));
    }

    [RelayCommand]
    private void RefreshSelectedOpenedFile()
    {
        var tab = SelectedOpenedFile;
        if (tab is null) return;

        if (!LocalFilePreviewHelper.TryReadTextPreview(tab.FullPath, out var content, out var statusNote, out var isBinary))
        {
            tab.StatusNote = statusNote;
            ShowToast(statusNote, "warn");
            return;
        }

        tab.Content = content;
        tab.StatusNote = statusNote;
        tab.IsBinary = isBinary;
        tab.ScrollTriggerVersion++;
        ShowToast($"Refreshed '{tab.FileName}'.", "info");
    }

    [RelayCommand]
    private void ToggleFileViewerWordWrap()
    {
        FileViewerWordWrap = !FileViewerWordWrap;
    }

    [RelayCommand]
    private void OpenSelectedFileInExternalIde()
    {
        var tab = SelectedOpenedFile;
        if (tab is null) return;
        OpenLocalFileInEditor(tab.FullPath, tab.HighlightStartLine, tab.HighlightEndLine);
    }

    [RelayCommand]
    private void QuoteFileSelectionToChat(Controls.FileQuotePayload? payload)
    {
        if (payload is null || string.IsNullOrWhiteSpace(payload.FilePath) || string.IsNullOrWhiteSpace(payload.SelectedText))
        {
            return;
        }

        var workspaceRoot = _activeConversation?.WorktreePath ?? SelectedProject?.LocalPath;
        var displayRef = payload.FilePath;
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            try
            {
                var rootFull = Path.GetFullPath(workspaceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var fileFull = Path.GetFullPath(payload.FilePath);
                if (fileFull.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    displayRef = fileFull[(rootFull.Length + 1)..].Replace('\\', '/');
                }
                else
                {
                    displayRef = Path.GetFileName(fileFull);
                }
            }
            catch
            {
                displayRef = Path.GetFileName(payload.FilePath);
            }
        }
        else
        {
            displayRef = Path.GetFileName(payload.FilePath);
        }

        var lineSuffix = payload.EndLine > payload.StartLine
            ? $"#L{payload.StartLine}-L{payload.EndLine}"
            : $"#L{payload.StartLine}";
        var lineBadge = payload.EndLine > payload.StartLine
            ? $"L{payload.StartLine}–L{payload.EndLine}"
            : $"L{payload.StartLine}";

        var snippet = payload.SelectedText.Replace("\r\n", "\n");
        var lines = snippet.Split('\n');
        if (lines.Length > 60)
        {
            snippet = string.Join('\n', lines.Take(60)) + "\n// ...[truncated]";
        }
        if (snippet.Length > 4000)
        {
            snippet = snippet[..4000] + "\n// ...[truncated]";
        }

        var ext = Path.GetExtension(payload.FilePath).TrimStart('.').ToLowerInvariant();
        var block = $"`{displayRef}{lineSuffix}`\n```{ext}\n{snippet}\n```";

        PromptText = string.IsNullOrWhiteSpace(PromptText)
            ? block + "\n\n"
            : $"{PromptText.TrimEnd()}\n\n{block}\n\n";

        ActiveView = "Chat";
        ShowToast($"Quoted {lineBadge} to chat.", "info");
    }
}
