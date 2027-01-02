using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Markdown;
using KryonDesk.Core.Models;

namespace KryonDesk.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public ObservableCollection<OpenedFileTabViewModel> OpenedFileTabs { get; } = [];
    public ObservableCollection<FileBrowserEntryViewModel> FileBrowserEntries { get; } = [];

    [ObservableProperty] private OpenedFileTabViewModel? _selectedOpenedFile;
    [ObservableProperty] private bool _fileViewerWordWrap;
    [ObservableProperty] private bool _isFileBrowserOpen = true;
    [ObservableProperty] private bool _isFileBrowserLoading;
    [ObservableProperty] private string _fileBrowserCurrentPath = string.Empty;
    [ObservableProperty] private string _fileBrowserStatusText = string.Empty;
    [ObservableProperty] private string _fileBrowserHostLabel = "Local";
    [ObservableProperty] private bool _isFileBrowserRemote;
    [ObservableProperty] private bool _canNavigateFileBrowserUp;

    private string _fileBrowserRootPath = string.Empty;
    private CancellationTokenSource? _fileBrowserCts;
    private string _previousViewBeforeEditor = "Chat";
    private bool _rightPanelWasVisibleBeforeEditor;

    public bool IsFilesTab => RightPanelTab == "Files";
    public bool HasOpenedFiles => OpenedFileTabs.Count > 0;
    public int OpenedFilesCount => OpenedFileTabs.Count;
    public bool HasDirtyOpenedFiles => OpenedFileTabs.Any(t => t.IsDirty);
    public bool ShowSidePanelFileEditor => !IsEditorView && SelectedOpenedFile is { IsBinary: false, IsImage: false };
    public bool ShowFullEditorControl => IsEditorView && SelectedOpenedFile is { IsBinary: false, IsImage: false };
    public bool ShowSidePanelImagePreview => !IsEditorView && SelectedOpenedFile is { ShowImagePreview: true };
    public bool ShowFullEditorImagePreview => IsEditorView && SelectedOpenedFile is { ShowImagePreview: true };
    public bool ShowSidePanelBinaryNotice => !IsEditorView && SelectedOpenedFile is { ShowBinaryFallback: true };
    public bool ShowFullEditorBinaryNotice => IsEditorView && SelectedOpenedFile is { ShowBinaryFallback: true };
    public bool ShowFileBrowserPane => IsFileBrowserOpen || !HasOpenedFiles;
    public bool HasFileBrowserStatus => !string.IsNullOrWhiteSpace(FileBrowserStatusText);
    public IBrush FilesTabForeground => IsFilesTab ? SolidColorBrush.Parse("#f3f4f6") : SolidColorBrush.Parse("#9a9aa6");
    public IBrush FilesTabBackground => IsFilesTab ? SolidColorBrush.Parse("#1c1c24") : Brushes.Transparent;

    partial void OnSelectedOpenedFileChanged(OpenedFileTabViewModel? value)
    {
        foreach (var tab in OpenedFileTabs)
        {
            tab.IsActive = ReferenceEquals(tab, value);
        }
        NotifyOpenedFileState();
    }

    private void NotifyOpenedFileState()
    {
        OnPropertyChanged(nameof(HasOpenedFiles));
        OnPropertyChanged(nameof(OpenedFilesCount));
        OnPropertyChanged(nameof(HasDirtyOpenedFiles));
        OnPropertyChanged(nameof(ShowSidePanelFileEditor));
        OnPropertyChanged(nameof(ShowFullEditorControl));
        OnPropertyChanged(nameof(ShowSidePanelImagePreview));
        OnPropertyChanged(nameof(ShowFullEditorImagePreview));
        OnPropertyChanged(nameof(ShowSidePanelBinaryNotice));
        OnPropertyChanged(nameof(ShowFullEditorBinaryNotice));
        OnPropertyChanged(nameof(ShowFileBrowserPane));
    }

    partial void OnIsFileBrowserOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFileBrowserPane));
    }

    partial void OnFileBrowserStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasFileBrowserStatus));
    }

    private void OnFileBrowserContextChanged()
    {
        // Batalkan listing folder in-flight dari project/host sebelumnya agar hasilnya tidak menimpa konteks baru
        var prevCts = Interlocked.Exchange(ref _fileBrowserCts, null);
        try
        {
            prevCts?.Cancel();
            prevCts?.Dispose();
        }
        catch (ObjectDisposedException) { }
        IsFileBrowserLoading = false;

        _fileBrowserRootPath = string.Empty;
        FileBrowserCurrentPath = string.Empty;
        FileBrowserEntries.Clear();
        FileBrowserStatusText = string.Empty;
        CanNavigateFileBrowserUp = false;

        if (SelectedHostMode == HostMode.Ssh && SelectedSshHost is not null)
        {
            IsFileBrowserRemote = true;
            FileBrowserHostLabel = string.IsNullOrWhiteSpace(SelectedSshHost.Name)
                ? SelectedSshHost.Host
                : SelectedSshHost.Name;
        }
        else
        {
            IsFileBrowserRemote = false;
            FileBrowserHostLabel = SelectedProject?.Name ?? "Local";
        }

        if ((IsFilesTab && IsRightPanelVisible) || (IsEditorView && ShowFileBrowserPane))
        {
            FireAndForget(LoadFileBrowserRootAsync(), nameof(LoadFileBrowserRootAsync));
        }
    }

    public async Task LoadFileBrowserRootAsync()
    {
        if (SelectedHostMode == HostMode.Ssh && SelectedSshHost is { } sshHost)
        {
            IsFileBrowserRemote = true;
            FileBrowserHostLabel = string.IsNullOrWhiteSpace(sshHost.Name) ? sshHost.Host : sshHost.Name;
            _fileBrowserRootPath = string.IsNullOrWhiteSpace(sshHost.DefaultRemotePath) ? "~" : sshHost.DefaultRemotePath.Trim();
            FileBrowserCurrentPath = _fileBrowserRootPath;
            await RefreshFileBrowserAsync();
            return;
        }

        IsFileBrowserRemote = false;
        var root = _activeConversation?.WorktreePath ?? SelectedProject?.LocalPath;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            _fileBrowserRootPath = string.Empty;
            FileBrowserCurrentPath = string.Empty;
            FileBrowserHostLabel = "Local";
            FileBrowserEntries.Clear();
            CanNavigateFileBrowserUp = false;
            FileBrowserStatusText = "Select a project or SSH host to browse files.";
            return;
        }

        _fileBrowserRootPath = Path.GetFullPath(root);
        FileBrowserCurrentPath = _fileBrowserRootPath;
        FileBrowserHostLabel = SelectedProject?.Name ?? Path.GetFileName(_fileBrowserRootPath);
        await RefreshFileBrowserAsync();
    }

    [RelayCommand]
    private void ToggleFileBrowser()
    {
        IsFileBrowserOpen = !IsFileBrowserOpen;
        if (IsFileBrowserOpen && FileBrowserEntries.Count == 0 && !IsFileBrowserLoading)
        {
            FireAndForget(LoadFileBrowserRootAsync(), nameof(LoadFileBrowserRootAsync));
        }
    }

    [RelayCommand]
    private async Task RefreshFileBrowserAsync()
    {
        _fileBrowserCts?.Cancel();
        _fileBrowserCts?.Dispose();
        var cts = new CancellationTokenSource();
        _fileBrowserCts = cts;
        var ct = cts.Token;

        IsFileBrowserLoading = true;
        FileBrowserStatusText = "Loading...";
        try
        {
            if (SelectedHostMode == HostMode.Ssh && SelectedSshHost is { } sshHost)
            {
                IsFileBrowserRemote = true;
                var target = string.IsNullOrWhiteSpace(FileBrowserCurrentPath)
                    ? (string.IsNullOrWhiteSpace(sshHost.DefaultRemotePath) ? "~" : sshHost.DefaultRemotePath.Trim())
                    : FileBrowserCurrentPath;

                var (handled, resolvedPath, entries, err) = await _sshPool.TryListDirectoryEntriesAsync(sshHost, target, ct);
                if (ct.IsCancellationRequested) return;

                FileBrowserEntries.Clear();
                if (!handled || !string.IsNullOrWhiteSpace(err))
                {
                    CanNavigateFileBrowserUp = false;
                    FileBrowserStatusText = string.IsNullOrWhiteSpace(err) ? "SSH connection failed." : err;
                    return;
                }

                if (!string.IsNullOrWhiteSpace(resolvedPath))
                {
                    FileBrowserCurrentPath = resolvedPath;
                    if (_fileBrowserRootPath == "~" || string.IsNullOrWhiteSpace(_fileBrowserRootPath))
                    {
                        _fileBrowserRootPath = resolvedPath;
                    }
                }

                foreach (var e in entries)
                {
                    FileBrowserEntries.Add(new FileBrowserEntryViewModel(e.Name, e.FullPath, e.IsDirectory, true, e.SizeBytes));
                }

                CanNavigateFileBrowserUp = SshSessionPool.GetRemoteParentPath(_fileBrowserRootPath, FileBrowserCurrentPath) is not null;
                FileBrowserStatusText = entries.Count == 0 ? "Empty folder." : string.Empty;
                return;
            }

            IsFileBrowserRemote = false;
            var localDir = FileBrowserCurrentPath;
            if (string.IsNullOrWhiteSpace(localDir) || !Directory.Exists(localDir))
            {
                var root = _activeConversation?.WorktreePath ?? SelectedProject?.LocalPath;
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                {
                    FileBrowserEntries.Clear();
                    CanNavigateFileBrowserUp = false;
                    FileBrowserStatusText = "Select a project or SSH host to browse files.";
                    return;
                }
                _fileBrowserRootPath = Path.GetFullPath(root);
                localDir = _fileBrowserRootPath;
                FileBrowserCurrentPath = localDir;
            }

            var fullDir = Path.GetFullPath(localDir);
            if (!IsPathInsideAnyTrustedRoot(fullDir))
            {
                FileBrowserEntries.Clear();
                CanNavigateFileBrowserUp = false;
                FileBrowserStatusText = "Blocked browsing outside workspace folders.";
                return;
            }

            var localEntries = await Task.Run(() =>
            {
                var di = new DirectoryInfo(fullDir);
                var list = new List<(string Name, string FullPath, bool IsDirectory, long SizeBytes)>();
                foreach (var d in di.EnumerateDirectories().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (d.Name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                        d.Name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                        d.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                        d.Name.Equals("obj", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    list.Add((d.Name, d.FullName, true, 0));
                }
                foreach (var f in di.EnumerateFiles().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add((f.Name, f.FullName, false, f.Length));
                }
                return list;
            }, ct);

            if (ct.IsCancellationRequested) return;

            FileBrowserEntries.Clear();
            // Bangun FileBrowserEntryViewModel di UI thread agar bebas crash thread-affinity Avalonia
            foreach (var item in localEntries)
            {
                FileBrowserEntries.Add(new FileBrowserEntryViewModel(item.Name, item.FullPath, item.IsDirectory, false, item.SizeBytes));
            }

            var rootNorm = string.IsNullOrWhiteSpace(_fileBrowserRootPath)
                ? string.Empty
                : Path.GetFullPath(_fileBrowserRootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var curNorm = fullDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            CanNavigateFileBrowserUp = !string.IsNullOrEmpty(rootNorm) &&
                                       curNorm.StartsWith(rootNorm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            FileBrowserStatusText = localEntries.Count == 0 ? "Empty folder." : string.Empty;
        }
        catch (OperationCanceledException)
        {
            // Dibatalkan oleh navigasi/refresh baru
        }
        catch (Exception ex)
        {
            FileBrowserStatusText = $"Unable to list folder: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_fileBrowserCts, cts))
            {
                IsFileBrowserLoading = false;
            }
        }
    }

    [RelayCommand]
    private async Task NavigateFileBrowserUpAsync()
    {
        if (IsFileBrowserRemote)
        {
            var parentRemote = SshSessionPool.GetRemoteParentPath(_fileBrowserRootPath, FileBrowserCurrentPath);
            if (parentRemote is null) return;
            FileBrowserCurrentPath = parentRemote;
            await RefreshFileBrowserAsync();
            return;
        }

        if (string.IsNullOrWhiteSpace(FileBrowserCurrentPath) || string.IsNullOrWhiteSpace(_fileBrowserRootPath))
        {
            return;
        }

        try
        {
            var parent = Directory.GetParent(FileBrowserCurrentPath)?.FullName;
            var rootNorm = Path.GetFullPath(_fileBrowserRootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parent is not null &&
                (parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Equals(rootNorm, StringComparison.OrdinalIgnoreCase) ||
                 parent.StartsWith(rootNorm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            {
                FileBrowserCurrentPath = parent;
                await RefreshFileBrowserAsync();
            }
        }
        catch (Exception ex)
        {
            FileBrowserStatusText = $"Unable to navigate up: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task OpenFileBrowserEntryAsync(FileBrowserEntryViewModel? entry)
    {
        if (entry is null) return;

        if (entry.IsDirectory)
        {
            FileBrowserCurrentPath = entry.FullPath;
            await RefreshFileBrowserAsync();
            return;
        }

        if (entry.IsRemote)
        {
            if (SelectedSshHost is not { } sshHost)
            {
                ShowToast("No active SSH host selected.", "warn");
                return;
            }
            await OpenRemoteFileInSidePanelAsync(sshHost, entry.FullPath);
            IsFileBrowserOpen = false;
            return;
        }

        OpenLocalFileInSidePanel(entry.FullPath);
        IsFileBrowserOpen = false;
    }

    public async Task OpenRemoteFileInSidePanelAsync(SshHostConfig host, string remotePath, int? startLine = null, int? endLine = null)
    {
        if (string.IsNullOrWhiteSpace(remotePath))
        {
            return;
        }

        bool handled, exists, isBinary;
        string content, statusNote, err;
        try
        {
            (handled, exists, content, statusNote, isBinary, err) = await _sshPool.TryReadFilePreviewAsync(host, remotePath);
        }
        catch (Exception ex)
        {
            _log.Error("SSH", $"Failed to read remote file '{remotePath}'", ex);
            ShowToast($"Unable to open remote file: {ex.Message}", "error");
            return;
        }

        if (!handled || !exists || !string.IsNullOrWhiteSpace(err))
        {
            ShowToast(string.IsNullOrWhiteSpace(err) ? "Unable to open remote file." : err, "warn");
            return;
        }

        var safeStart = startLine is >= 1 ? startLine : null;
        var safeEnd = safeStart.HasValue
            ? (endLine is >= 1 && endLine >= safeStart ? endLine : safeStart)
            : null;

        var hostLabel = string.IsNullOrWhiteSpace(host.Name) ? host.Host : host.Name;
        var tabKey = $"ssh://{host.Id}:{remotePath}";
        var existing = OpenedFileTabs.FirstOrDefault(t =>
            t.TabKey.Equals(tabKey, StringComparison.OrdinalIgnoreCase));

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
            var breadcrumb = LocalFilePreviewHelper.FormatRemoteBreadcrumb(remotePath, host.DefaultRemotePath, hostLabel);
            var badge = FileTypeBadgeHelper.Resolve(remotePath);
            var tab = new OpenedFileTabViewModel(remotePath, breadcrumb, badge.Glyph, badge.ColorHex)
            {
                IsRemote = true,
                SshHostId = host.Id,
                RemotePath = remotePath,
                RemoteHostLabel = hostLabel,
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

        NotifyOpenedFileState();
        if (!IsEditorView)
        {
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

        Bitmap? loadedBitmap = null;
        int imgWidth = 0;
        int imgHeight = 0;
        string imgFormat = string.Empty;
        string content = string.Empty;
        string statusNote = string.Empty;
        bool isBinary = false;
        bool isTruncated = false;

        var isLoadedImage = LocalFilePreviewHelper.IsSupportedImageFile(fullPath) &&
                            TryLoadLocalImageForTab(fullPath, out loadedBitmap, out imgWidth, out imgHeight, out imgFormat, out statusNote);

        if (!isLoadedImage)
        {
            if (!LocalFilePreviewHelper.TryReadTextPreview(fullPath, out content, out statusNote, out isBinary, out isTruncated))
            {
                ShowToast(statusNote, "warn");
                return;
            }
        }

        var safeStart = startLine is >= 1 ? startLine : null;
        var safeEnd = safeStart.HasValue
            ? (endLine is >= 1 && endLine >= safeStart ? endLine : safeStart)
            : null;

        var existing = OpenedFileTabs.FirstOrDefault(t =>
            !t.IsRemote && t.FullPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            if (isLoadedImage)
            {
                existing.SetImagePreview(loadedBitmap, imgWidth, imgHeight, imgFormat, statusNote);
            }
            else if (!existing.IsDirty)
            {
                // Pertahankan perubahan belum tersimpan bila user mengklik ulang file yang sedang diedit
                existing.ClearImagePreview();
                existing.SavedContent = content;
                existing.Content = content;
                existing.StatusNote = statusNote;
                existing.IsBinary = isBinary;
                existing.IsTruncated = isTruncated;
                existing.IsDirty = false;
            }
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
                HighlightStartLine = safeStart,
                HighlightEndLine = safeEnd,
                ScrollTriggerVersion = 1
            };

            if (isLoadedImage)
            {
                tab.SetImagePreview(loadedBitmap, imgWidth, imgHeight, imgFormat, statusNote);
            }
            else
            {
                tab.SavedContent = content;
                tab.Content = content;
                tab.StatusNote = statusNote;
                tab.IsBinary = isBinary;
                tab.IsTruncated = isTruncated;
                tab.IsDirty = false;
            }

            OpenedFileTabs.Add(tab);
            SelectedOpenedFile = tab;
        }

        NotifyOpenedFileState();

        if (IsEditorView)
        {
            if (SelectedOpenedFile is { CanEdit: true } opened)
            {
                opened.IsEditMode = true;
            }
            return;
        }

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
        if (tab.IsDirty)
        {
            AskConfirm(
                "Unsaved Changes",
                $"'{tab.FileName}' has unsaved changes. Discard changes and close this tab?",
                () => ForceCloseOpenedFileTab(tab));
            return;
        }

        ForceCloseOpenedFileTab(tab);
    }

    private void ForceCloseOpenedFileTab(OpenedFileTabViewModel tab)
    {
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

        NotifyOpenedFileState();
        // Dispose tab setelah dilepas dari UI agar kontrol <Image> tidak membaca bitmap ter-dispose
        tab.Dispose();
        if (OpenedFileTabs.Count == 0 && IsEditorView)
        {
            ActiveView = "Chat";
        }
    }

    private bool TryLoadLocalImageForTab(
        string fullPath,
        out Bitmap? bitmap,
        out int width,
        out int height,
        out string formatLabel,
        out string statusNote)
    {
        bitmap = null;
        width = 0;
        height = 0;
        formatLabel = string.Empty;
        statusNote = string.Empty;

        if (!LocalFilePreviewHelper.TryReadImageBytes(fullPath, out var bytes, out formatLabel, out statusNote))
        {
            return false;
        }

        try
        {
            using var ms = new MemoryStream(bytes);
            var loaded = new Bitmap(ms);
            bitmap = loaded;
            width = loaded.PixelSize.Width;
            height = loaded.PixelSize.Height;
            statusNote = $"{formatLabel} · {width} × {height} px · {LocalFilePreviewHelper.FormatFileSize(bytes.Length)}";
            return true;
        }
        catch (Exception ex)
        {
            bitmap?.Dispose();
            bitmap = null;
            statusNote = $"Unable to decode image: {ex.Message}";
            _log.Warn("FileViewer", $"Image decode failed for '{fullPath}': {ex.Message}");
            return false;
        }
    }

    [RelayCommand]
    private void ZoomInOpenedImage()
    {
        var tab = SelectedOpenedFile;
        if (tab is not { ShowImagePreview: true }) return;
        tab.IsImageFitToPanel = false;
        tab.ImageZoom = Math.Clamp(Math.Round((tab.ImageZoom + 0.25) * 4.0) / 4.0, 0.25, 4.0);
    }

    [RelayCommand]
    private void ZoomOutOpenedImage()
    {
        var tab = SelectedOpenedFile;
        if (tab is not { ShowImagePreview: true }) return;
        tab.IsImageFitToPanel = false;
        tab.ImageZoom = Math.Clamp(Math.Round((tab.ImageZoom - 0.25) * 4.0) / 4.0, 0.25, 4.0);
    }

    [RelayCommand]
    private void ToggleOpenedImageFitMode()
    {
        var tab = SelectedOpenedFile;
        if (tab is not { ShowImagePreview: true }) return;
        if (tab.IsImageFitToPanel)
        {
            tab.IsImageFitToPanel = false;
            tab.ImageZoom = 1.0;
        }
        else
        {
            tab.IsImageFitToPanel = true;
        }
    }

    [RelayCommand]
    private void SetOpenedImageActualSize()
    {
        var tab = SelectedOpenedFile;
        if (tab is not { ShowImagePreview: true }) return;
        tab.IsImageFitToPanel = false;
        tab.ImageZoom = 1.0;
    }

    [RelayCommand]
    private void OpenOpenedImageInLightbox()
    {
        var tab = SelectedOpenedFile;
        if (tab is not { ShowImagePreview: true } || tab.IsRemote) return;
        if (!TryLoadLocalImageForTab(tab.FullPath, out var fullBitmap, out _, out _, out _, out var statusNote) || fullBitmap is null)
        {
            ShowToast(statusNote, "warn");
            return;
        }

        var oldBitmap = PreviewImageBitmap;
        PreviewImageBitmap = fullBitmap;
        oldBitmap?.Dispose();
        PreviewImageTitle = tab.FileName;
        PreviewImageSubtitle = statusNote;
        IsImagePreviewOpen = true;
    }

    [RelayCommand]
    private void ToggleSelectedFileEditMode()
    {
        var tab = SelectedOpenedFile;
        if (tab is null) return;

        if (!tab.CanEdit)
        {
            ShowToast(tab.EditDisabledReason, "warn");
            return;
        }

        if (tab.IsEditMode && tab.IsDirty)
        {
            ShowToast("Save (Ctrl+S) or Revert changes before exiting Edit mode.", "warn");
            return;
        }

        tab.IsEditMode = !tab.IsEditMode;
    }

    [RelayCommand]
    private void SaveSelectedOpenedFile()
    {
        var tab = SelectedOpenedFile;
        if (tab is null || !tab.CanEdit)
        {
            return;
        }

        if (!IsPathInsideAnyTrustedRoot(tab.FullPath))
        {
            _log.Warn("Security", $"Blocked saving file outside workspace folders: {tab.FullPath}");
            ShowToast("Blocked saving file outside workspace folders.", "warn");
            return;
        }

        if (!LocalFilePreviewHelper.TrySaveTextFile(tab.FullPath, tab.Content, out var statusNote))
        {
            ShowToast(statusNote, "error");
            return;
        }

        tab.MarkSaved(tab.Content, statusNote);
        OnPropertyChanged(nameof(HasDirtyOpenedFiles));
        ShowToast($"Saved '{tab.FileName}'.", "success");
        FireAndForget(RefreshGitWorkbenchAsync(), nameof(RefreshGitWorkbenchAsync));
    }

    [RelayCommand]
    private void RevertSelectedOpenedFile()
    {
        var tab = SelectedOpenedFile;
        if (tab is null || !tab.IsDirty)
        {
            return;
        }

        tab.Content = tab.SavedContent;
        tab.IsDirty = false;
        tab.ScrollTriggerVersion++;
        OnPropertyChanged(nameof(HasDirtyOpenedFiles));
        ShowToast($"Reverted changes in '{tab.FileName}'.", "info");
    }

    [RelayCommand]
    private void OpenFullEditorView()
    {
        if (SelectedOpenedFile is null && OpenedFileTabs.Count > 0)
        {
            SelectedOpenedFile = OpenedFileTabs[0];
        }

        if (SelectedOpenedFile is { CanEdit: true } tab)
        {
            tab.IsEditMode = true;
        }

        if (!IsEditorView)
        {
            _previousViewBeforeEditor = ActiveView;
            _rightPanelWasVisibleBeforeEditor = IsRightPanelVisible;
        }

        ActiveView = "Editor";
        if (RightPanelTab == "Files")
        {
            IsRightPanelVisible = false;
        }
    }

    [RelayCommand]
    private void CloseFullEditorView()
    {
        ActiveView = string.IsNullOrWhiteSpace(_previousViewBeforeEditor) || _previousViewBeforeEditor == "Editor"
            ? "Chat"
            : _previousViewBeforeEditor;

        if (HasOpenedFiles)
        {
            RightPanelTab = "Files";
            IsRightPanelVisible = true;
        }
        else if (_rightPanelWasVisibleBeforeEditor)
        {
            IsRightPanelVisible = true;
        }
    }

    [RelayCommand]
    private async Task RefreshSelectedOpenedFileAsync()
    {
        var tab = SelectedOpenedFile;
        if (tab is null) return;

        if (tab.IsRemote)
        {
            var host = _sshHosts.FirstOrDefault(h => h.Id == tab.SshHostId);
            if (host is null || string.IsNullOrWhiteSpace(tab.RemotePath))
            {
                ShowToast("SSH host for this file is no longer available.", "warn");
                return;
            }
            bool handled, exists, isBinary;
            string content, statusNote, err;
            try
            {
                (handled, exists, content, statusNote, isBinary, err) = await _sshPool.TryReadFilePreviewAsync(host, tab.RemotePath);
            }
            catch (Exception ex)
            {
                _log.Error("SSH", $"Failed to refresh remote file '{tab.RemotePath}'", ex);
                tab.StatusNote = $"Refresh failed: {ex.Message}";
                ShowToast(tab.StatusNote, "error");
                return;
            }
            if (!handled || !exists || !string.IsNullOrWhiteSpace(err))
            {
                tab.StatusNote = string.IsNullOrWhiteSpace(err) ? "Refresh failed." : err;
                ShowToast(tab.StatusNote, "warn");
                return;
            }
            tab.Content = content;
            tab.StatusNote = statusNote;
            tab.IsBinary = isBinary;
            tab.ScrollTriggerVersion++;
            NotifyOpenedFileState();
            ShowToast($"Refreshed '{tab.FileName}' from SSH.", "info");
            return;
        }

        if (LocalFilePreviewHelper.IsSupportedImageFile(tab.FullPath) &&
            TryLoadLocalImageForTab(tab.FullPath, out var refreshedBitmap, out var rw, out var rh, out var rFmt, out var rNote))
        {
            tab.SetImagePreview(refreshedBitmap, rw, rh, rFmt, rNote);
            NotifyOpenedFileState();
            ShowToast($"Refreshed '{tab.FileName}'.", "info");
            return;
        }

        if (!LocalFilePreviewHelper.TryReadTextPreview(tab.FullPath, out var localContent, out var localStatus, out var localBinary, out var localTruncated))
        {
            tab.StatusNote = localStatus;
            ShowToast(localStatus, "warn");
            return;
        }

        tab.ClearImagePreview();
        tab.IsBinary = localBinary;
        tab.IsTruncated = localTruncated;
        tab.MarkSaved(localContent, localStatus);
        tab.ScrollTriggerVersion++;
        NotifyOpenedFileState();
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
        if (tab.IsRemote)
        {
            ShowToast("Remote SSH files are previewed directly inside KryonDesk's Side Panel.", "info");
            return;
        }
        OpenLocalFileInEditor(tab.FullPath, tab.HighlightStartLine, tab.HighlightEndLine);
    }

    [RelayCommand]
    private void QuoteFileSelectionToChat(Controls.FileQuotePayload? payload)
    {
        if (payload is null || string.IsNullOrWhiteSpace(payload.FilePath) || string.IsNullOrWhiteSpace(payload.SelectedText))
        {
            return;
        }

        string displayRef;
        if (SelectedOpenedFile is { IsRemote: true } remoteTab &&
            string.Equals(remoteTab.RemotePath, payload.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            displayRef = $"[SSH:{remoteTab.RemoteHostLabel}] {remoteTab.RemotePath}";
        }
        else
        {
            var workspaceRoot = _activeConversation?.WorktreePath ?? SelectedProject?.LocalPath;
            displayRef = payload.FilePath;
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

    // Sinkronkan tab editor/file terbuka, Git Workbench, dan File Browser setelah /rewind atau revert file tunggal
    private void SyncWorkspaceViewsAfterFileRollback(IReadOnlyList<string> restoredPaths, IReadOnlyList<string> deletedPaths)
    {
        var restoredSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in restoredPaths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            try { restoredSet.Add(Path.GetFullPath(p)); } catch { }
        }

        var deletedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in deletedPaths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            try { deletedSet.Add(Path.GetFullPath(p)); } catch { }
        }

        foreach (var tab in OpenedFileTabs.ToList())
        {
            if (tab.IsRemote || string.IsNullOrWhiteSpace(tab.FullPath))
            {
                continue;
            }

            string tabFull;
            try { tabFull = Path.GetFullPath(tab.FullPath); }
            catch { continue; }

            if (deletedSet.Contains(tabFull) || !File.Exists(tabFull))
            {
                ForceCloseOpenedFileTab(tab);
                continue;
            }

            if (restoredSet.Contains(tabFull))
            {
                if (LocalFilePreviewHelper.IsSupportedImageFile(tabFull) &&
                    TryLoadLocalImageForTab(tabFull, out var rBmp, out var rw, out var rh, out var rFmt, out var rStatus))
                {
                    tab.SetImagePreview(rBmp, rw, rh, rFmt, rStatus);
                }
                else if (LocalFilePreviewHelper.TryReadTextPreview(tabFull, out var content, out var statusNote, out var isBinary, out var isTruncated))
                {
                    tab.ClearImagePreview();
                    tab.IsBinary = isBinary;
                    tab.IsTruncated = isTruncated;
                    tab.MarkSaved(content, statusNote);
                    tab.ScrollTriggerVersion++;
                }
            }
        }

        OnPropertyChanged(nameof(HasDirtyOpenedFiles));
        NotifyOpenedFileState();
        FireAndForget(RefreshGitWorkbenchAsync(), nameof(RefreshGitWorkbenchAsync));
        if (FileBrowserEntries.Count > 0 || (IsRightPanelVisible && RightPanelTab == "Files"))
        {
            FireAndForget(RefreshFileBrowserAsync(), nameof(RefreshFileBrowserAsync));
        }
    }
}
