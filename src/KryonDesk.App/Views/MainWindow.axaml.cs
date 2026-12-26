using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KryonDesk.App.Services;
using KryonDesk.App.ViewModels;
using KryonDesk.Core.Models;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.App.Views;

public sealed partial class MainWindow : Window
{
    private bool _isResizingSidebar;
    private double _resizeStartX;
    private double _resizeStartWidth;
    private bool _isResizingRightPanel;
    private double _rightResizeStartX;
    private double _rightResizeStartWidth;
    private long _lastIdleEscapeTickMs;
    private MainWindowViewModel? _subscribedVm;
    private double _lastNormalX;
    private double _lastNormalY;
    private double _lastNormalWidth = 1360;
    private double _lastNormalHeight = 840;
    private bool _hasNormalBounds;

    public MainWindow()
    {
        InitializeComponent();
        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
        KeyDown += OnGlobalKeyDown;
        PositionChanged += OnWindowPositionChanged;
        PropertyChanged += OnWindowPropertyChanged;
        DataContextChanged += OnWindowDataContextChanged;
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    private void OnWindowDataContextChanged(object? sender, EventArgs e)
    {
        AttachVmSubscription();
    }

    private void AttachVmSubscription()
    {
        if (ReferenceEquals(_subscribedVm, Vm)) return;
        DetachVmSubscription();
        _subscribedVm = Vm;
        if (_subscribedVm is not null)
        {
            _subscribedVm.PropertyChanged += OnVmPropertyChanged;
            _subscribedVm.ExportConversationRequested += OnExportConversationRequested;
            _subscribedVm.ExportBackupRequested += OnExportBackupRequested;
            _subscribedVm.RestoreBackupRequested += OnRestoreBackupRequested;
            AppAnimationPolicy.ForceSmoothAnimations = _subscribedVm.ForceSmoothAnimations;
        }
    }

    private void DetachVmSubscription()
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.PropertyChanged -= OnVmPropertyChanged;
            _subscribedVm.ExportConversationRequested -= OnExportConversationRequested;
            _subscribedVm.ExportBackupRequested -= OnExportBackupRequested;
            _subscribedVm.RestoreBackupRequested -= OnRestoreBackupRequested;
            _subscribedVm = null;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        var vm = _subscribedVm;
        if (vm is null) return;

        if (args.PropertyName == nameof(MainWindowViewModel.IsRenameModalOpen) && vm.IsRenameModalOpen)
        {
            Dispatcher.UIThread.Post(() =>
            {
                RenameTitleBox.Focus();
                RenameTitleBox.SelectAll();
            });
        }
        else if (args.PropertyName == nameof(MainWindowViewModel.IsSearchOpen) && vm.IsSearchOpen)
        {
            Dispatcher.UIThread.Post(() =>
            {
                QuickSearchBox.Focus();
                if (!string.IsNullOrEmpty(QuickSearchBox.Text))
                {
                    QuickSearchBox.SelectAll();
                }
            });
        }
        else if (args.PropertyName == nameof(MainWindowViewModel.ForceSmoothAnimations))
        {
            AppAnimationPolicy.ForceSmoothAnimations = vm.ForceSmoothAnimations;
        }
        else if (args.PropertyName is nameof(MainWindowViewModel.IsSidebarVisible) or nameof(MainWindowViewModel.IsRightPanelVisible))
        {
            ClampPanelsToCurrentWindowWidth();
        }
    }

    private void ClampPanelsToCurrentWindowWidth()
    {
        if (Vm is null || Bounds.Width <= 0) return;
        var (clampedSide, clampedRight) = WorkspaceLayoutClamper.ClampPanelWidths(
            Bounds.Width,
            Vm.IsSidebarVisible,
            Vm.SidebarWidth,
            Vm.IsRightPanelVisible,
            Vm.RightPanelWidth);
        if (Math.Abs(clampedSide - Vm.SidebarWidth) > 0.5)
        {
            Vm.SidebarWidth = clampedSide;
        }
        if (Math.Abs(clampedRight - Vm.RightPanelWidth) > 0.5)
        {
            Vm.RightPanelWidth = clampedRight;
        }
    }

    private double GetCurrentScaling()
    {
        var screen = Screens.ScreenFromPoint(Position) ?? Screens.Primary ?? Screens.All.FirstOrDefault();
        return screen is { Scaling: > 0 } ? screen.Scaling : (RenderScaling > 0 ? RenderScaling : 1.0);
    }

    private void CaptureNormalBounds()
    {
        if (WindowState != Avalonia.Controls.WindowState.Normal) return;
        // Hindari koordinat sentinel Windows saat proses minimize (-32000, -32000)
        if (Position.X <= -10000 || Position.Y <= -10000) return;

        var scaling = GetCurrentScaling();
        var w = Width > 0 && !double.IsNaN(Width) ? Width : Bounds.Width;
        var h = Height > 0 && !double.IsNaN(Height) ? Height : Bounds.Height;
        if (w < 100 || h < 100) return;

        _lastNormalX = Position.X / scaling;
        _lastNormalY = Position.Y / scaling;
        _lastNormalWidth = w;
        _lastNormalHeight = h;
        _hasNormalBounds = true;
    }

    private void OnWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        CaptureNormalBounds();
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == ClientSizeProperty || change.Property == BoundsProperty)
        {
            CaptureNormalBounds();
            ClampPanelsToCurrentWindowWidth();
        }
        else if (change.Property == WindowStateProperty)
        {
            UpdateMaximizeRestoreVisual();
        }
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (Vm is null) return;
        AttachVmSubscription();
        var saved = Vm.WindowStateService.Load();

        var screens = Screens.All;
        if (screens.Count > 0)
        {
            // Konversi WorkingArea dari physical pixels ke DIPs memakai screen.Scaling
            var dipBounds = screens.Select(s =>
            {
                var scale = s.Scaling > 0 ? s.Scaling : 1.0;
                var left = s.WorkingArea.X / scale;
                var top = s.WorkingArea.Y / scale;
                return (Screen: s, Scale: scale, Left: left, Top: top, Right: left + s.WorkingArea.Width / scale, Bottom: top + s.WorkingArea.Height / scale);
            }).ToList();

            var minX = dipBounds.Min(b => b.Left);
            var minY = dipBounds.Min(b => b.Top);
            var maxX = dipBounds.Max(b => b.Right);
            var maxY = dipBounds.Max(b => b.Bottom);
            var clamped = WindowStateService.ClampToVirtualBounds(saved, minX, minY, maxX, maxY);

            var target = dipBounds.FirstOrDefault(b =>
                clamped.X >= b.Left && clamped.X < b.Right &&
                clamped.Y >= b.Top && clamped.Y < b.Bottom);
            var restoreScale = target.Screen is not null
                ? target.Scale
                : (Screens.Primary is { Scaling: > 0 } primary ? primary.Scaling : 1.0);

            Width = clamped.Width;
            Height = clamped.Height;
            Position = new PixelPoint(
                (int)Math.Round(clamped.X * restoreScale),
                (int)Math.Round(clamped.Y * restoreScale));

            _lastNormalX = clamped.X;
            _lastNormalY = clamped.Y;
            _lastNormalWidth = clamped.Width;
            _lastNormalHeight = clamped.Height;
            _hasNormalBounds = true;

            if (clamped.IsMaximized)
            {
                WindowState = Avalonia.Controls.WindowState.Maximized;
            }
        }
        UpdateMaximizeRestoreVisual();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (Vm is null) return;
        if (WindowState == Avalonia.Controls.WindowState.Normal)
        {
            CaptureNormalBounds();
        }

        var isMax = WindowState == Avalonia.Controls.WindowState.Maximized;
        var scaling = GetCurrentScaling();
        var state = new KryonDesk.Core.Models.WindowState
        {
            X = _hasNormalBounds ? _lastNormalX : Position.X / scaling,
            Y = _hasNormalBounds ? _lastNormalY : Position.Y / scaling,
            Width = _hasNormalBounds ? _lastNormalWidth : 1360,
            Height = _hasNormalBounds ? _lastNormalHeight : 840,
            IsMaximized = isMax
        };
        Vm.WindowStateService.Save(state);
    }

    protected override void OnClosed(EventArgs e)
    {
        DetachVmSubscription();
        Opened -= OnWindowOpened;
        Closing -= OnWindowClosing;
        KeyDown -= OnGlobalKeyDown;
        PositionChanged -= OnWindowPositionChanged;
        PropertyChanged -= OnWindowPropertyChanged;
        DataContextChanged -= OnWindowDataContextChanged;
        base.OnClosed(e);
    }

    private static bool IsBlockingModalOpen(MainWindowViewModel vm)
        => vm.IsSettingsOpen || vm.IsAboutOpen || vm.IsConfirmOpen ||
           vm.IsRenameModalOpen || vm.IsRewindModalOpen || vm.IsImagePreviewOpen;

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            // Abaikan shortcut navigasi global saat modal lain sedang aktif
            if (IsBlockingModalOpen(Vm))
            {
                return;
            }

            if (e.Key == Key.K)
            {
                e.Handled = true;
                Vm.ToggleSearchCommand.Execute(null);
            }
            else if (e.Key == Key.B)
            {
                e.Handled = true;
                Vm.ToggleSidebarCommand.Execute(null);
            }
            else if (e.Key == Key.N)
            {
                e.Handled = true;
                Vm.NewConversationCommand.Execute(null);
            }
        }
        else if (e.Key == Key.Escape)
        {
            // Ikuti urutan z-order overlay dari paling atas ke bawah agar modal teratas tertutup lebih dulu
            if (Vm.IsRewindModalOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.CancelRewindCommand.Execute(null);
            }
            else if (Vm.IsRenameModalOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.CancelRenameConversationCommand.Execute(null);
            }
            else if (Vm.IsConfirmOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.CancelConfirmCommand.Execute(null);
            }
            else if (Vm.IsSearchOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.IsSearchOpen = false;
            }
            else if (Vm.IsAboutOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.IsAboutOpen = false;
            }
            else if (Vm.IsSettingsOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.IsSettingsOpen = false;
            }
            else if (Vm.IsImagePreviewOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.CloseImagePreviewCommand.Execute(null);
            }
            else if (Vm.IsChatView && !Vm.IsGenerating && Vm.Messages.Count > 0)
            {
                // Double-Esc dalam 450ms membuka picker /rewind untuk semua provider
                var now = Environment.TickCount64;
                if (_lastIdleEscapeTickMs > 0 && now - _lastIdleEscapeTickMs <= 450)
                {
                    _lastIdleEscapeTickMs = 0;
                    e.Handled = true;
                    Vm.OpenRewindModalCommand.Execute(null);
                }
                else
                {
                    _lastIdleEscapeTickMs = now;
                }
            }
            else
            {
                _lastIdleEscapeTickMs = 0;
            }
        }
    }

    private void OnRenameBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Vm.ConfirmRenameConversationCommand.Execute(null);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Vm.CancelRenameConversationCommand.Execute(null);
        }
    }

    private static bool IsInteractiveTitleBarSource(object? source)
    {
        if (source is not Visual visual) return false;
        return visual is Button or TextBox or ComboBox ||
               visual.FindAncestorOfType<Button>() is not null ||
               visual.FindAncestorOfType<TextBox>() is not null ||
               visual.FindAncestorOfType<ComboBox>() is not null;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount == 1 &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
            !IsInteractiveTitleBarSource(e.Source) &&
            e.Source is Border or TextBlock or DockPanel)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (!IsInteractiveTitleBarSource(e.Source) &&
            e.Source is Border or TextBlock or DockPanel)
        {
            ToggleMaximize();
        }
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
        => WindowState = Avalonia.Controls.WindowState.Minimized;

    private void OnMaximizeRestoreClick(object? sender, RoutedEventArgs e)
        => ToggleMaximize();

    private void ToggleMaximize()
        => WindowState = WindowState == Avalonia.Controls.WindowState.Maximized
            ? Avalonia.Controls.WindowState.Normal
            : Avalonia.Controls.WindowState.Maximized;

    private void UpdateMaximizeRestoreVisual()
    {
        var isMaximized = WindowState == Avalonia.Controls.WindowState.Maximized;
        if (MaximizeRestoreIcon is not null)
        {
            MaximizeRestoreIcon.IconName = isMaximized ? "window-restore" : "square";
        }
        if (MaximizeRestoreButton is not null)
        {
            var label = isMaximized ? "Restore" : "Maximize";
            ToolTip.SetTip(MaximizeRestoreButton, label);
            Avalonia.Automation.AutomationProperties.SetName(MaximizeRestoreButton, label);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
        => Close();

    private void OnExitClick(object? sender, RoutedEventArgs e)
        => Close();

    private async void OnAddProjectClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is null) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Add Project Folder",
                AllowMultiple = false
            });

            var path = folders.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                Vm.AddProjectFolder(path);
            }
        }
        catch (OperationCanceledException)
        {
            // Dibatalkan oleh pengguna
        }
        catch (Exception ex)
        {
            ReportUiError("add project folder", ex);
        }
    }

    private async void OnBrowseNotificationSoundClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is null) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select Notification WAV Sound",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("WAV Audio") { Patterns = ["*.wav"] }
                ]
            });

            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                Vm.ImportCustomNotificationSound(path);
            }
        }
        catch (OperationCanceledException)
        {
            // Dibatalkan oleh pengguna
        }
        catch (Exception ex)
        {
            ReportUiError("select notification sound", ex);
        }
    }

    private async void OnExportMarkdownClick(object? sender, RoutedEventArgs e)
        => await ExportConversationWithPickerAsync(null, "md");

    private async void OnExportHtmlClick(object? sender, RoutedEventArgs e)
        => await ExportConversationWithPickerAsync(null, "html");

    private async void OnExportBackupRequested()
    {
        try
        {
            if (Vm is null) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export Encrypted Portable Backup",
                SuggestedFileName = $"kryondesk-backup-{DateTime.Now:yyyyMMdd}.kryonbackup",
                DefaultExtension = "kryonbackup",
                FileTypeChoices =
                [
                    new FilePickerFileType("KryonDesk Encrypted Backup") { Patterns = ["*.kryonbackup"] }
                ]
            });
            var path = file?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                Vm.ExportEncryptedBackupToFile(path);
            }
        }
        catch (OperationCanceledException)
        {
            // Dibatalkan oleh pengguna
        }
        catch (Exception ex)
        {
            ReportUiError("export encrypted backup", ex);
        }
    }

    private async void OnRestoreBackupRequested()
    {
        try
        {
            if (Vm is null) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Restore Encrypted Portable Backup",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("KryonDesk Encrypted Backup") { Patterns = ["*.kryonbackup"] }
                ]
            });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                Vm.RestoreEncryptedBackupFromFile(path);
            }
        }
        catch (OperationCanceledException)
        {
            // Dibatalkan oleh pengguna
        }
        catch (Exception ex)
        {
            ReportUiError("restore encrypted backup", ex);
        }
    }

    private async void OnExportConversationRequested(ConversationRecord conversation, string format)
        => await ExportConversationWithPickerAsync(conversation, format);

    private async Task ExportConversationWithPickerAsync(ConversationRecord? conv, string format)
    {
        var isHtml = string.Equals(format, "html", StringComparison.OrdinalIgnoreCase);
        var ext = isHtml ? "html" : "md";
        try
        {
            if (Vm is null) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = isHtml ? "Export Conversation (HTML)" : "Export Conversation (Markdown)",
                SuggestedFileName = Vm.GetExportSuggestedFileName(conv, ext),
                DefaultExtension = ext,
                FileTypeChoices = isHtml
                    ? [new FilePickerFileType("HTML Document") { Patterns = ["*.html", "*.htm"] }]
                    : [new FilePickerFileType("Markdown") { Patterns = ["*.md"] }]
            });
            if (file is null) return;

            var content = isHtml
                ? Vm.ExportConversationHtml(conv)
                : Vm.ExportConversationMarkdown(conv);

            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            await writer.WriteAsync(content);
            Vm.ShowToast(isHtml ? "Conversation exported to HTML." : "Conversation exported to Markdown.", "success");
        }
        catch (OperationCanceledException)
        {
            // Dibatalkan oleh pengguna
        }
        catch (Exception ex)
        {
            ReportUiError(isHtml ? "export conversation to HTML" : "export conversation to Markdown", ex);
        }
    }

    private void ReportUiError(string action, Exception ex)
    {
        var safeMsg = Program.RedactText(ex.Message);
        Trace.TraceError($"[MainWindow] Failed to {action}: {safeMsg}");
        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                Vm?.ShowToast($"Failed to {action}: {safeMsg}", "error");
            }
            else
            {
                Dispatcher.UIThread.Post(() => Vm?.ShowToast($"Failed to {action}: {safeMsg}", "error"));
            }
        }
        catch { }
    }

    private void OnOpenGitHubClick(object? sender, RoutedEventArgs e)
        => OpenUrl("https://github.com/aozora-kenzu");

    private void OnOpenTelegramClick(object? sender, RoutedEventArgs e)
        => OpenUrl("https://t.me/AozoraKZ");

    private void OnOpenDonateClick(object? sender, RoutedEventArgs e)
        => OpenUrl("https://sociabuzz.com/akz_team/tribe");

    private void OnSidebarResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _isResizingSidebar = true;
        _resizeStartX = e.GetPosition(this).X;
        _resizeStartWidth = Vm.SidebarWidth;
        e.Pointer.Capture(SidebarResizeHandle);
        e.Handled = true;
    }

    private void OnSidebarResizeMoved(object? sender, PointerEventArgs e)
    {
        if (!_isResizingSidebar || Vm is null) return;
        var delta = e.GetPosition(this).X - _resizeStartX;
        Vm.SidebarWidth = Math.Clamp(Math.Round(_resizeStartWidth + delta), 200, 480);
        e.Handled = true;
    }

    private void OnSidebarResizeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isResizingSidebar || Vm is null) return;
        _isResizingSidebar = false;
        e.Pointer.Capture(null);
        Vm.SaveSidebarWidth(Vm.SidebarWidth);
        e.Handled = true;
    }

    private void OnSidebarResizeCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isResizingSidebar = false;
    }

    private void OnSidebarResizeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is null) return;
        Vm.AutoFitSidebarWidth();
        Vm.SaveSidebarWidth(0);
        e.Handled = true;
    }

    private void OnRightPanelResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _isResizingRightPanel = true;
        _rightResizeStartX = e.GetPosition(this).X;
        _rightResizeStartWidth = Vm.RightPanelWidth;
        e.Pointer.Capture(RightPanelResizeHandle);
        e.Handled = true;
    }

    private void OnRightPanelResizeMoved(object? sender, PointerEventArgs e)
    {
        if (!_isResizingRightPanel || Vm is null) return;
        // Arah drag kanan berlawanan dengan sidebar kiri (drag ke kiri = perlebar)
        var delta = e.GetPosition(this).X - _rightResizeStartX;
        var maxAllowed = Math.Min(1100, Math.Max(260, Bounds.Width - 420));
        Vm.RightPanelWidth = Math.Clamp(Math.Round(_rightResizeStartWidth - delta), 260, maxAllowed);
        e.Handled = true;
    }

    private void OnRightPanelResizeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isResizingRightPanel || Vm is null) return;
        _isResizingRightPanel = false;
        e.Pointer.Capture(null);
        Vm.SaveRightPanelWidth(Vm.RightPanelWidth);
        e.Handled = true;
    }

    private void OnRightPanelResizeCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isResizingRightPanel = false;
    }

    private void OnRightPanelResizeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is null) return;
        Vm.SaveRightPanelWidth(420);
        e.Handled = true;
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { /* abaikan bila tidak ada browser default */ }
    }
}
