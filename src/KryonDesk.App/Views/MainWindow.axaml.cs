using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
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

    public MainWindow()
    {
        InitializeComponent();
        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
        KeyDown += OnGlobalKeyDown;
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (Vm is null) return;
        Vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.IsRenameModalOpen) && Vm.IsRenameModalOpen)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    RenameTitleBox.Focus();
                    RenameTitleBox.SelectAll();
                });
            }
        };
        var saved = Vm.WindowStateService.Load();

        var screens = Screens.All;
        if (screens.Count > 0)
        {
            var minX = screens.Min(s => (double)s.WorkingArea.X);
            var minY = screens.Min(s => (double)s.WorkingArea.Y);
            var maxX = screens.Max(s => (double)(s.WorkingArea.X + s.WorkingArea.Width));
            var maxY = screens.Max(s => (double)(s.WorkingArea.Y + s.WorkingArea.Height));
            var clamped = WindowStateService.ClampToVirtualBounds(saved, minX, minY, maxX, maxY);
            Width = clamped.Width;
            Height = clamped.Height;
            Position = new PixelPoint((int)clamped.X, (int)clamped.Y);
            if (clamped.IsMaximized)
            {
                WindowState = Avalonia.Controls.WindowState.Maximized;
            }
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (Vm is null) return;
        var isMax = WindowState == Avalonia.Controls.WindowState.Maximized;
        var state = new KryonDesk.Core.Models.WindowState
        {
            X = Position.X,
            Y = Position.Y,
            Width = isMax ? 1360 : Width,
            Height = isMax ? 840 : Height,
            IsMaximized = isMax
        };
        Vm.WindowStateService.Save(state);
    }

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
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

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is Border or TextBlock or DockPanel)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Border or TextBlock or DockPanel)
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

    private void OnCloseClick(object? sender, RoutedEventArgs e)
        => Close();

    private void OnExitClick(object? sender, RoutedEventArgs e)
        => Close();

    private async void OnAddProjectClick(object? sender, RoutedEventArgs e)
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

    private async void OnExportMarkdownClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Conversation",
            SuggestedFileName = "conversation.md",
            DefaultExtension = "md"
        });
        if (file is null) return;

        await using var stream = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(Vm.ExportConversationMarkdown());
        Vm.ShowToast("Conversation exported to Markdown.", "success");
    }

    private void OnOpenGitHubClick(object? sender, RoutedEventArgs e)
        => OpenUrl("https://github.com/aozora-kenzu");

    private void OnOpenTelegramClick(object? sender, RoutedEventArgs e)
        => OpenUrl("https://t.me/AozoraKZ");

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
        var maxAllowed = Math.Min(780, Math.Max(340, Bounds.Width - 420));
        Vm.RightPanelWidth = Math.Clamp(Math.Round(_rightResizeStartWidth - delta), 300, maxAllowed);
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
