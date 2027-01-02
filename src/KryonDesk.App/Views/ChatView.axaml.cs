using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Media.Transformation;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KryonDesk.App.Services;
using KryonDesk.App.ViewModels;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;

namespace KryonDesk.App.Views;

public sealed partial class ChatView : UserControl
{
    private bool _isPointerInUsageArea;
    private int _usageHoverCloseVersion;
    private int _scheduledUsageCloseVersion;
    private bool _isPointerInOrchestratorArea;
    private int _orchestratorHoverCloseVersion;
    private int _scheduledOrchestratorCloseVersion;
    private bool _isPointerInEffortArea;
    private int _effortHoverCloseVersion;
    private int _scheduledEffortCloseVersion;
    private bool _isScrollNavActive;
    private bool _isPointerInScrollNav;
    private int _scrollNavHideVersion;
    private int _scheduledScrollNavHideVersion;
    private bool _isAutoScrollPinned = true;
    private bool _isProgrammaticScroll;
    private bool _scrollToBottomQueued;
    private bool _postLayoutScrollQueued;
    private double _lastProgrammaticTargetY;
    private long _lastProgrammaticScrollTickMs;
    private long _lastUserScrollInputTickMs;
    private long _lastEarlierLoadCompletedTickMs;
    private bool _isScrollbarPointerPressed;
    private ScrollViewer? _chatScrollViewer;
    private MainWindowViewModel? _subscribedVm;
    private DispatcherTimer? _smoothScrollTimer;
    private DispatcherTimer? _scrollNavHideTimer;
    private DispatcherTimer? _orchestratorCloseTimer;
    private DispatcherTimer? _effortCloseTimer;
    private DispatcherTimer? _usageCloseTimer;
    private DispatcherTimer? _turnNavCloseTimer;
    private bool _isPointerInTurnNavDot;
    private bool _isPointerInTurnNavCard;
    private bool _isFocusInTurnNavDot;
    private bool _isFocusInTurnNavCard;
    private int _turnNavCloseVersion;
    private int _scheduledTurnNavCloseVersion;
    private ChatTurnNavDotViewModel? _hoveredTurnDot;

    public ChatView()
    {
        InitializeComponent();
        // Gunakan Tunneling agar Enter mengirim pesan dan Ctrl+V menangani paste gambar sebelum TextBox memprosesnya
        PromptBox.AddHandler(InputElement.KeyDownEvent, OnPromptPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(InputElement.KeyDownEvent, OnChatViewKeyDown, RoutingStrategies.Bubble);
        ComposerCard.AddHandler(DragDrop.DragOverEvent, OnComposerDragOver);
        ComposerCard.AddHandler(DragDrop.DropEvent, OnComposerDrop);
        MessagesItemsControl.TemplateApplied += OnMessagesTemplateApplied;
        DataContextChanged += OnChatDataContextChanged;
        AttachVmSubscription();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachVmSubscription();
        // Pasang ulang ScrollViewer saat re-attach karena TemplateApplied tidak dipanggil ulang
        if (_chatScrollViewer is null)
        {
            var scrollViewer = MessagesItemsControl.GetVisualChildren()
                .OfType<ScrollViewer>()
                .FirstOrDefault(s => s.Name == "PART_ScrollViewer");
            AttachChatScrollViewer(scrollViewer);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        HideTurnNavPreview();
        StopPopupAndScrollTimers();
        DetachChatScrollViewer();
        if (_subscribedVm is not null)
        {
            _subscribedVm.ScrollToBottomRequested -= OnScrollToBottomRequested;
            _subscribedVm.TurnCompletedTrimRequested -= OnTurnCompletedTrimRequested;
            _subscribedVm = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void StopPopupAndScrollTimers()
    {
        _scrollNavHideTimer?.Stop();
        _orchestratorCloseTimer?.Stop();
        _effortCloseTimer?.Stop();
        _usageCloseTimer?.Stop();
        _turnNavCloseTimer?.Stop();
    }

    private void DetachChatScrollViewer()
    {
        StopSmoothScrollChase();
        if (_chatScrollViewer is null) return;
        _chatScrollViewer.ScrollChanged -= OnChatScrollChanged;
        _chatScrollViewer.RemoveHandler(InputElement.PointerWheelChangedEvent, OnChatScrollPointerWheelChanged);
        _chatScrollViewer.RemoveHandler(InputElement.PointerPressedEvent, OnChatScrollPointerPressed);
        _chatScrollViewer.RemoveHandler(InputElement.PointerMovedEvent, OnChatScrollPointerMoved);
        _chatScrollViewer.RemoveHandler(InputElement.PointerReleasedEvent, OnChatScrollPointerReleased);
        _chatScrollViewer.RemoveHandler(InputElement.PointerCaptureLostEvent, OnChatScrollPointerCaptureLost);
        _chatScrollViewer.RemoveHandler(InputElement.KeyDownEvent, OnChatScrollKeyDown);
        _chatScrollViewer.RemoveHandler(Control.RequestBringIntoViewEvent, OnChatScrollRequestBringIntoView);
        _isScrollbarPointerPressed = false;
        _chatScrollViewer = null;
    }

    private void OnMessagesTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        AttachChatScrollViewer(e.NameScope.Find<ScrollViewer>("PART_ScrollViewer"));
    }

    private void AttachChatScrollViewer(ScrollViewer? scrollViewer)
    {
        DetachChatScrollViewer();

        _chatScrollViewer = scrollViewer;
        if (_chatScrollViewer is not null)
        {
            _chatScrollViewer.ScrollChanged += OnChatScrollChanged;
            _chatScrollViewer.AddHandler(InputElement.PointerWheelChangedEvent, OnChatScrollPointerWheelChanged, RoutingStrategies.Tunnel, handledEventsToo: true);
            _chatScrollViewer.AddHandler(InputElement.PointerPressedEvent, OnChatScrollPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            _chatScrollViewer.AddHandler(InputElement.PointerMovedEvent, OnChatScrollPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
            _chatScrollViewer.AddHandler(InputElement.PointerReleasedEvent, OnChatScrollPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
            _chatScrollViewer.AddHandler(InputElement.PointerCaptureLostEvent, OnChatScrollPointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
            _chatScrollViewer.AddHandler(InputElement.KeyDownEvent, OnChatScrollKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
            _chatScrollViewer.AddHandler(Control.RequestBringIntoViewEvent, OnChatScrollRequestBringIntoView, RoutingStrategies.Tunnel | RoutingStrategies.Bubble);
            if (_isAutoScrollPinned)
            {
                OnScrollToBottomRequested(false);
            }
        }
    }

    private bool HasRecentUserScrollInput()
        => _isScrollbarPointerPressed || (Environment.TickCount64 - _lastUserScrollInputTickMs) <= 350;

    private static bool IsScrollbarSource(object? source)
    {
        if (source is not Visual visual) return false;
        return visual is ScrollBar or Thumb || visual.FindAncestorOfType<ScrollBar>() is not null;
    }

    private void OnChatScrollPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        _lastUserScrollInputTickMs = Environment.TickCount64;
        if (e.Delta.Y > 0)
        {
            StopSmoothScrollChase();
        }
        if (e.Delta.Y > 0 &&
            _chatScrollViewer is { } sv &&
            sv.Offset.Y <= ChatMessageWindowHelper.TopLoadThresholdPx &&
            Vm is { HasEarlierMessages: true, IsLoadingEarlierMessages: false } &&
            (Environment.TickCount64 - _lastEarlierLoadCompletedTickMs) >= 350)
        {
            _isAutoScrollPinned = false;
            _ = TriggerLoadEarlierMessagesAsync();
        }
    }

    private void OnChatScrollPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsScrollbarSource(e.Source))
        {
            StopSmoothScrollChase();
            _isScrollbarPointerPressed = true;
            _lastUserScrollInputTickMs = Environment.TickCount64;
        }
    }

    private void OnChatScrollPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isScrollbarPointerPressed)
        {
            _lastUserScrollInputTickMs = Environment.TickCount64;
        }
    }

    private void OnChatScrollPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isScrollbarPointerPressed)
        {
            _lastUserScrollInputTickMs = Environment.TickCount64;
            _isScrollbarPointerPressed = false;
        }
    }

    private void OnChatScrollPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_isScrollbarPointerPressed)
        {
            _lastUserScrollInputTickMs = Environment.TickCount64;
            _isScrollbarPointerPressed = false;
        }
    }

    private void OnChatScrollKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Up or Key.Down)
        {
            _lastUserScrollInputTickMs = Environment.TickCount64;
            if (e.Key is Key.PageUp or Key.Home or Key.Up)
            {
                StopSmoothScrollChase();
            }
        }
    }

    private void OnChatScrollRequestBringIntoView(object? sender, RequestBringIntoViewEventArgs e)
    {
        // Cegah kontrol anak (mis. MarkdownView / AvaloniaEdit / tombol action bar pasca FinishStreaming) menarik ScrollViewer naik ke atas
        if (_isAutoScrollPinned && !HasRecentUserScrollInput())
        {
            e.Handled = true;
        }
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    private void OnChatDataContextChanged(object? sender, EventArgs e)
    {
        HideTurnNavPreview();
        AttachVmSubscription();
    }

    private void AttachVmSubscription()
    {
        if (ReferenceEquals(_subscribedVm, Vm)) return;
        if (_subscribedVm is not null)
        {
            _subscribedVm.ScrollToBottomRequested -= OnScrollToBottomRequested;
            _subscribedVm.TurnCompletedTrimRequested -= OnTurnCompletedTrimRequested;
        }
        _subscribedVm = Vm;
        if (_subscribedVm is not null)
        {
            _subscribedVm.ScrollToBottomRequested += OnScrollToBottomRequested;
            _subscribedVm.TurnCompletedTrimRequested += OnTurnCompletedTrimRequested;
        }
    }

    private void OnTurnCompletedTrimRequested()
    {
        if (!_isAutoScrollPinned || Vm is null)
        {
            return;
        }

        var trimmed = Vm.TrimMessageWindowIfNeeded(isAutoScrollPinned: true, forceToTarget: false);
        if (trimmed > 0)
        {
            ScrollToBottomCore();
            SchedulePostLayoutScrollToBottom();
        }
    }

    private void OnLoadEarlierMessagesClick(object? sender, RoutedEventArgs e)
    {
        _isAutoScrollPinned = false;
        _ = TriggerLoadEarlierMessagesAsync();
    }

    private async Task TriggerLoadEarlierMessagesAsync()
    {
        var vm = Vm;
        if (vm is null || !vm.HasEarlierMessages || vm.IsLoadingEarlierMessages)
        {
            return;
        }

        var loaded = await vm.LoadEarlierMessagesAsync(ExecuteWithScrollAnchor);
        if (loaded > 0)
        {
            _lastEarlierLoadCompletedTickMs = Environment.TickCount64;
            if (_isScrollNavActive || _isPointerInScrollNav)
            {
                UpdateScrollButtonsVisibility();
            }
        }
    }

    private void ExecuteWithScrollAnchor(Action prependAction)
    {
        if (_chatScrollViewer is not { } sv)
        {
            prependAction();
            return;
        }

        var oldOffsetY = sv.Offset.Y;
        var oldExtentHeight = sv.Extent.Height;
        _isProgrammaticScroll = true;
        _lastUserScrollInputTickMs = 0;
        try
        {
            prependAction();
            sv.UpdateLayout();
            var newExtentHeight = sv.Extent.Height;
            var anchoredY = ChatMessageWindowHelper.ComputeAnchoredOffsetY(
                oldOffsetY,
                oldExtentHeight,
                newExtentHeight,
                sv.Viewport.Height);
            _lastProgrammaticTargetY = anchoredY;
            _lastProgrammaticScrollTickMs = Environment.TickCount64;
            sv.Offset = new Vector(sv.Offset.X, anchoredY);
        }
        finally
        {
            _isProgrammaticScroll = false;
        }
    }

    private bool ShouldUseSmoothStreamScroll()
        => Vm is { IsGenerating: true } vm && AppAnimationPolicy.ShouldAnimate(vm.ReducedMotion);

    private void StopSmoothScrollChase()
    {
        _smoothScrollTimer?.Stop();
    }

    private void EnsureSmoothScrollChase()
    {
        if (!_isAutoScrollPinned || _chatScrollViewer is not { } sv)
        {
            StopSmoothScrollChase();
            return;
        }

        var targetY = Math.Max(0.0, sv.Extent.Height - sv.Viewport.Height);
        var gap = targetY - sv.Offset.Y;
        if (gap <= 0.5)
        {
            if (Math.Abs(gap) > 0.5)
            {
                ScrollToBottomCore();
            }
            return;
        }

        // Untuk lompatan besar atau mode ReducedMotion/idle, langsung snap agar tidak terasa lambat
        if (!ShouldUseSmoothStreamScroll() || gap > 420.0)
        {
            StopSmoothScrollChase();
            ScrollToBottomCore();
            return;
        }

        if (_smoothScrollTimer is null)
        {
            _smoothScrollTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(16),
                DispatcherPriority.Render,
                OnSmoothScrollTick);
        }

        if (!_smoothScrollTimer.IsEnabled)
        {
            _smoothScrollTimer.Start();
        }
    }

    private void OnSmoothScrollTick(object? sender, EventArgs e)
    {
        if (!_isAutoScrollPinned || HasRecentUserScrollInput() || _chatScrollViewer is not { } sv)
        {
            StopSmoothScrollChase();
            return;
        }

        var targetY = Math.Max(0.0, sv.Extent.Height - sv.Viewport.Height);
        var currentY = sv.Offset.Y;
        var gap = targetY - currentY;

        if (Math.Abs(gap) <= 0.75)
        {
            if (Math.Abs(gap) > 0.1)
            {
                SetProgrammaticScrollOffset(sv, targetY);
            }
            StopSmoothScrollChase();
            return;
        }

        if (gap < 0 || !ShouldUseSmoothStreamScroll() || gap > 420.0)
        {
            SetProgrammaticScrollOffset(sv, targetY);
            StopSmoothScrollChase();
            return;
        }

        // Kejar bagian bawah dengan kurva ease-out lembut (~60 FPS) tanpa lompatan kasar saat baris baru muncul
        var step = Math.Max(0.85, gap * 0.28);
        var nextY = Math.Min(targetY, currentY + step);
        SetProgrammaticScrollOffset(sv, nextY);
    }

    private void SetProgrammaticScrollOffset(ScrollViewer sv, double targetY)
    {
        if (_isProgrammaticScroll) return;
        _isProgrammaticScroll = true;
        try
        {
            _lastProgrammaticTargetY = targetY;
            _lastProgrammaticScrollTickMs = Environment.TickCount64;
            sv.Offset = new Vector(sv.Offset.X, targetY);
        }
        finally
        {
            _isProgrammaticScroll = false;
        }

        if (_isScrollNavActive || _isPointerInScrollNav)
        {
            UpdateScrollButtonsVisibility();
        }
    }

    private void OnScrollToBottomRequested(bool force)
    {
        if (force)
        {
            HideTurnNavPreview();
            StopSmoothScrollChase();
            _isAutoScrollPinned = true;
            _isScrollbarPointerPressed = false;
            _lastUserScrollInputTickMs = 0;
            _isScrollNavActive = false;
            _scrollNavHideTimer?.Stop();
            ApplyScrollButtonState(ScrollUpButton, false, -6);
            ApplyScrollButtonState(ScrollDownButton, false, 6);
        }
        if (!_isAutoScrollPinned)
        {
            return;
        }

        if (!force && ShouldUseSmoothStreamScroll())
        {
            EnsureSmoothScrollChase();
            return;
        }

        if (!_scrollToBottomQueued)
        {
            _scrollToBottomQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _scrollToBottomQueued = false;
                if (_isAutoScrollPinned)
                {
                    ScrollToBottomCore();
                }
            }, DispatcherPriority.Render);
        }

        // Jadwalkan satu pass tambahan pasca-layout agar tinggi akhir setelah MarkdownView/action bar terukur tetap menempel di bawah
        SchedulePostLayoutScrollToBottom();
    }

    private void SchedulePostLayoutScrollToBottom()
    {
        if (_postLayoutScrollQueued || !_isAutoScrollPinned)
        {
            return;
        }

        _postLayoutScrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _postLayoutScrollQueued = false;
            if (!_isAutoScrollPinned)
            {
                return;
            }

            if (ShouldUseSmoothStreamScroll())
            {
                EnsureSmoothScrollChase();
            }
            else
            {
                ScrollToBottomCore();
            }
        }, DispatcherPriority.Background);
    }

    private void ScrollToBottomCore()
    {
        if (_isProgrammaticScroll || _chatScrollViewer is not { } sv) return;
        var targetY = Math.Max(0.0, sv.Extent.Height - sv.Viewport.Height);
        if (Math.Abs(sv.Offset.Y - targetY) <= 0.5)
        {
            return;
        }

        SetProgrammaticScrollOffset(sv, targetY);
        SyncActiveTurnDotFromViewport();
    }

    private bool HasHigherWindowOverlayOpen()
        => Vm is not null &&
           (Vm.IsRewindModalOpen || Vm.IsRenameModalOpen || Vm.IsConfirmOpen ||
            Vm.IsSearchOpen || Vm.IsAboutOpen || Vm.IsSettingsOpen);

    private void OnChatViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;

        if (e.Key == Key.Escape && Vm.IsImagePreviewOpen && !HasHigherWindowOverlayOpen())
        {
            e.Handled = true;
            Vm.CloseImagePreviewCommand.Execute(null);
            return;
        }

        var isPaste = (e.Key == Key.V && e.KeyModifiers == KeyModifiers.Control) ||
                      (e.Key == Key.Insert && e.KeyModifiers == KeyModifiers.Shift);
        if (isPaste && e.Source is not TextBox)
        {
            e.Handled = true;
            _ = HandlePromptPasteAsync(fallbackToTextBoxPaste: false);
        }
    }

    private void OnPromptPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;

        if (e.Key == Key.Escape && Vm.IsImagePreviewOpen && !HasHigherWindowOverlayOpen())
        {
            e.Handled = true;
            Vm.CloseImagePreviewCommand.Execute(null);
            return;
        }

        var isPaste = (e.Key == Key.V && e.KeyModifiers == KeyModifiers.Control) ||
                      (e.Key == Key.Insert && e.KeyModifiers == KeyModifiers.Shift);
        if (isPaste)
        {
            e.Handled = true;
            _ = HandlePromptPasteAsync(fallbackToTextBoxPaste: true);
            return;
        }

        if (e.Key == Key.Tab && !e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            if (Vm.IsAutocompleteOpen && Vm.AutocompleteSuggestions.Count > 0)
            {
                e.Handled = true;
                Vm.ApplySuggestionCommand.Execute(Vm.AutocompleteSuggestions[0]);
                Dispatcher.UIThread.Post(() =>
                {
                    PromptBox.Focus();
                    PromptBox.CaretIndex = PromptBox.Text?.Length ?? 0;
                });
                return;
            }
        }

        if (e.Key == Key.Enter)
        {
            var hasShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var hasOtherMods = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Alt);

            if (!hasShift && !hasOtherMods)
            {
                if (Vm.IsAutocompleteOpen && Vm.AutocompleteSuggestions.Count > 0)
                {
                    e.Handled = true;
                    Vm.ApplySuggestionCommand.Execute(Vm.AutocompleteSuggestions[0]);
                    Dispatcher.UIThread.Post(() =>
                    {
                        PromptBox.Focus();
                        PromptBox.CaretIndex = PromptBox.Text?.Length ?? 0;
                    });
                    return;
                }

                if (!Vm.IsGenerating)
                {
                    e.Handled = true;
                    _ = Vm.SendMessageCommand.ExecuteAsync(null);
                    return;
                }
            }
            else if (hasShift && !hasOtherMods)
            {
                var (handled, newText, newCaret) = ComposerListHelper.HandleShiftEnter(PromptBox.Text, PromptBox.CaretIndex);
                if (handled)
                {
                    e.Handled = true;
                    Vm.PromptText = newText;
                    PromptBox.Text = newText;
                    PromptBox.CaretIndex = Math.Clamp(newCaret, 0, newText.Length);
                    return;
                }
            }
        }
        else if (e.Key == Key.Escape)
        {
            Vm.IsAutocompleteOpen = false;
        }
    }

    private async void OnPickNewProjectClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            ProjectSelectorButton.Flyout?.Hide();
            var top = TopLevel.GetTopLevel(this);
            if (top is null || Vm is null) return;

            var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Project Folder",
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
            ReportUiError("select project folder", ex);
        }
    }

    private void OnSelectLocalHostClick(object? sender, RoutedEventArgs e)
    {
        HostSelectorButton.Flyout?.Hide();
        Vm?.SelectLocalHostCommand.Execute(null);
    }

    private void OnSelectSshHostClick(object? sender, RoutedEventArgs e)
    {
        var host = (sender as Button)?.Tag as SshHostConfig ?? (sender as Control)?.DataContext as SshHostConfig;
        HostSelectorButton.Flyout?.Hide();
        if (host is not null)
        {
            Vm?.SelectSshHostCommand.Execute(host);
        }
    }

    private void OnManageSshHostsClick(object? sender, RoutedEventArgs e)
    {
        HostSelectorButton.Flyout?.Hide();
        Vm?.OpenSettingsCommand.Execute("Ssh");
    }

    private void OnSelectProjectClick(object? sender, RoutedEventArgs e)
    {
        // Baca Tag/DataContext sebelum Hide() karena Avalonia melepas DataContext & binding Flyout secara sinkron saat ditutup
        var proj = (sender as Button)?.Tag as ProjectItem ?? (sender as Control)?.DataContext as ProjectItem;
        ProjectSelectorButton.Flyout?.Hide();
        if (proj is not null)
        {
            Vm?.SelectProjectCommand.Execute(proj);
        }
    }

    private void OnSelectNoProjectClick(object? sender, RoutedEventArgs e)
    {
        ProjectSelectorButton.Flyout?.Hide();
        Vm?.SelectProjectCommand.Execute(null);
    }

    private void OnCheckoutBranchClick(object? sender, RoutedEventArgs e)
    {
        var branch = (sender as Button)?.Tag as string ?? (sender as Control)?.DataContext as string;
        BranchSelectorButton.Flyout?.Hide();
        if (!string.IsNullOrWhiteSpace(branch))
        {
            _ = Vm?.CheckoutBranchCommand.ExecuteAsync(branch);
        }
    }

    private void OnCreateWorktreeClick(object? sender, RoutedEventArgs e)
    {
        BranchSelectorButton.Flyout?.Hide();
        _ = Vm?.CreateWorktreeCommand.ExecuteAsync(null);
    }

    private void OnInsertPrefixClick(object? sender, RoutedEventArgs e)
    {
        var prefix = (sender as Button)?.Tag as string;
        AddContextButton.Flyout?.Hide();
        if (!string.IsNullOrEmpty(prefix))
        {
            Vm?.InsertPrefixCommand.Execute(prefix);
            PromptBox.Focus();
        }
    }

    private void OnAttachGitDiffClick(object? sender, RoutedEventArgs e)
    {
        AddContextButton.Flyout?.Hide();
        _ = Vm?.AttachGitDiffCommand.ExecuteAsync(null);
    }

    private void OnSelectWorkspaceModeClick(object? sender, RoutedEventArgs e)
    {
        var mode = (sender as Button)?.Tag as string;
        WorkspaceModeButton.Flyout?.Hide();
        if (!string.IsNullOrEmpty(mode))
        {
            Vm?.SetWorkspaceModeCommand.Execute(mode);
        }
    }

    private void OnSelectPermissionClick(object? sender, RoutedEventArgs e)
    {
        var mode = (sender as Button)?.Tag as string;
        PermissionSelectorButton.Flyout?.Hide();
        if (!string.IsNullOrEmpty(mode))
        {
            Vm?.SetPermissionModeCommand.Execute(mode);
        }
    }

    private async Task HandlePromptPasteAsync(bool fallbackToTextBoxPaste)
    {
        var vm = Vm;
        var top = TopLevel.GetTopLevel(this);
        var clipboard = top?.Clipboard;

        if (vm is null || clipboard is null)
        {
            if (fallbackToTextBoxPaste)
            {
                await Dispatcher.UIThread.InvokeAsync(() => PromptBox.Paste());
            }
            return;
        }

        // 1. Prioritas utama: bitmap langsung dari clipboard Windows (Snipping Tool, Win+Shift+S, Copy Image)
        try
        {
            using var bitmap = await clipboard.TryGetBitmapAsync();
            if (bitmap is not null)
            {
                using var ms = new MemoryStream();
                bitmap.Save(ms, PngBitmapEncoderOptions.Default);
                var bytes = ms.ToArray();
                if (bytes.Length > 0)
                {
                    var width = bitmap.PixelSize.Width;
                    var height = bitmap.PixelSize.Height;
                    await Dispatcher.UIThread.InvokeAsync(() => vm.AttachClipboardImage(bytes, width, height));
                    return;
                }
            }
        }
        catch
        {
            // Clipboard mungkin terkunci sementara atau tidak berisi bitmap standar
        }

        // 2. Fallback: raw format PNG dari aplikasi browser/screenshot tertentu
        try
        {
            var pngFormat = DataFormat.CreateBytesPlatformFormat("PNG");
            var pngBytes = await clipboard.TryGetValueAsync(pngFormat);
            if (pngBytes is { Length: > 0 })
            {
                var width = 0;
                var height = 0;
                try
                {
                    using var ms = new MemoryStream(pngBytes);
                    using var bmp = new Bitmap(ms);
                    width = bmp.PixelSize.Width;
                    height = bmp.PixelSize.Height;
                }
                catch { }

                await Dispatcher.UIThread.InvokeAsync(() => vm.AttachClipboardImage(pngBytes, width, height));
                return;
            }
        }
        catch
        {
        }

        // 3. Fallback: file gambar yang di-copy dari File Explorer
        try
        {
            var files = await clipboard.TryGetFilesAsync();
            if (files is { Length: > 0 })
            {
                var imagePaths = files
                    .Select(f => f.TryGetLocalPath())
                    .Where(p => !string.IsNullOrWhiteSpace(p) && ImageAttachmentHelper.IsSupportedImageExtension(p!))
                    .Cast<string>()
                    .ToList();

                if (imagePaths.Count > 0)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        foreach (var path in imagePaths)
                        {
                            vm.AttachImageFile(path);
                        }
                    });
                    return;
                }
            }
        }
        catch
        {
        }

        // 4. Bila bukan gambar, lanjutkan paste teks normal bawaan TextBox
        if (fallbackToTextBoxPaste)
        {
            await Dispatcher.UIThread.InvokeAsync(() => PromptBox.Paste());
        }
    }

    private void OnComposerDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    private void OnComposerDrop(object? sender, DragEventArgs e)
    {
        if (Vm is null) return;
        try
        {
            var files = e.DataTransfer.TryGetFiles();
            if (files is null || files.Length == 0) return;

            foreach (var f in files)
            {
                var path = f.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (ImageAttachmentHelper.IsSupportedImageExtension(path))
                {
                    Vm.AttachImageFile(path);
                }
                else
                {
                    Vm.AttachFile(path);
                }
            }
            e.Handled = true;
        }
        catch
        {
        }
    }

    private async void OnAttachImagesClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            AddContextButton.Flyout?.Hide();
            var top = TopLevel.GetTopLevel(this);
            if (top is null || Vm is null) return;

            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Attach Images",
                AllowMultiple = true,
                FileTypeFilter =
                [
                    new FilePickerFileType("Images")
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif", "*.bmp"]
                    }
                ]
            });

            foreach (var f in files)
            {
                var path = f.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    Vm.AttachImageFile(path);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Dibatalkan oleh pengguna
        }
        catch (Exception ex)
        {
            ReportUiError("attach images", ex);
        }
    }

    private async void OnAttachFilesClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            AddContextButton.Flyout?.Hide();
            var top = TopLevel.GetTopLevel(this);
            if (top is null || Vm is null) return;

            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Attach Files",
                AllowMultiple = true
            });

            foreach (var f in files)
            {
                var path = f.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    Vm.AttachFile(path);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Dibatalkan oleh pengguna
        }
        catch (Exception ex)
        {
            ReportUiError("attach files", ex);
        }
    }

    private async void OnAttachFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            AddContextButton.Flyout?.Hide();
            var top = TopLevel.GetTopLevel(this);
            if (top is null || Vm is null) return;

            var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Attach Folder",
                AllowMultiple = false
            });

            var path = folders.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                Vm.AttachFolder(path);
            }
        }
        catch (OperationCanceledException)
        {
            // Dibatalkan oleh pengguna
        }
        catch (Exception ex)
        {
            ReportUiError("attach folder", ex);
        }
    }

    private async void OnCopyMessageClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var text = (sender as Button)?.Tag as string;
            if (string.IsNullOrWhiteSpace(text) && (sender as Control)?.DataContext is ChatMessageViewModel msgVm)
            {
                text = msgVm.Content;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                Vm?.ShowToast("No text content to copy.", "info");
                return;
            }

            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is not null)
            {
                await top.Clipboard.SetTextAsync(text);
                Vm?.ShowToast("Copied response to clipboard.", "success");
            }
        }
        catch (Exception ex)
        {
            ReportUiError("copy response to clipboard", ex);
        }
    }

    private void ReportUiError(string action, Exception ex)
    {
        var safeMsg = Program.RedactText(ex.Message);
        Trace.TraceError($"[ChatView] Failed to {action}: {safeMsg}");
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

    private void OnFeedbackUpClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            Vm?.SetMessageFeedbackCommand.Execute($"{id}|Up");
        }
    }

    private void OnFeedbackDownClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            Vm?.SetMessageFeedbackCommand.Execute($"{id}|Down");
        }
    }

    private void OnScrollTopClick(object? sender, RoutedEventArgs e)
    {
        _isAutoScrollPinned = false;
        _chatScrollViewer?.ScrollToHome();
        UpdateScrollButtonsVisibility();
    }

    private void OnScrollBottomClick(object? sender, RoutedEventArgs e)
    {
        _isAutoScrollPinned = true;
        _lastUserScrollInputTickMs = 0;
        Vm?.TrimMessageWindowIfNeeded(isAutoScrollPinned: true, forceToTarget: true);
        ScrollToBottomCore();
        SchedulePostLayoutScrollToBottom();
        UpdateScrollButtonsVisibility();
    }

    private void OnChatScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_isProgrammaticScroll || _chatScrollViewer is not { } sv)
        {
            return;
        }

        var maxOffset = sv.Extent.Height - sv.Viewport.Height;
        if (maxOffset <= 48.0)
        {
            _isAutoScrollPinned = true;
            _isScrollNavActive = false;
            ApplyScrollButtonState(ScrollUpButton, false, -6);
            ApplyScrollButtonState(ScrollDownButton, false, 6);
            SyncActiveTurnDotFromViewport();
            return;
        }

        // Abaikan notifikasi scroll-down tertunda yang berasal dari auto-scroll programatik
        if (e.OffsetDelta.Y > 0 &&
            Math.Abs(e.ExtentDelta.Y) <= 0.5 &&
            Math.Abs(e.ViewportDelta.Y) <= 0.5 &&
            Environment.TickCount64 - _lastProgrammaticScrollTickMs <= 200 &&
            Math.Abs(sv.Offset.Y - _lastProgrammaticTargetY) <= 4.0)
        {
            return;
        }

        var hasUserInput = HasRecentUserScrollInput();
        var (nextPinned, isManualScroll) = ChatScrollVisibilityHelper.UpdateAutoScrollPin(
            _isAutoScrollPinned,
            sv.Offset.Y,
            sv.Extent.Height,
            sv.Viewport.Height,
            e.OffsetDelta.Y,
            e.ExtentDelta.Y,
            e.ViewportDelta.Y,
            hasUserScrollInput: hasUserInput);

        _isAutoScrollPinned = nextPinned;

        var isLayoutChange = Math.Abs(e.ExtentDelta.Y) > 0.5 || Math.Abs(e.ViewportDelta.Y) > 0.5;
        if (!isManualScroll)
        {
            if (_isAutoScrollPinned && (isLayoutChange || e.OffsetDelta.Y < -0.5))
            {
                if (ShouldUseSmoothStreamScroll() && e.ExtentDelta.Y > 0.5 && e.OffsetDelta.Y >= -0.5)
                {
                    // Kejar pertumbuhan tinggi saat streaming secara halus tanpa lompatan mendadak
                    EnsureSmoothScrollChase();
                }
                else
                {
                    // Sinkronkan offset langsung & pasca-layout agar reflow / FinishStreaming tidak melompat naik ke atas
                    StopSmoothScrollChase();
                    ScrollToBottomCore();
                    SchedulePostLayoutScrollToBottom();
                }
            }
            else if (_isScrollNavActive || _isPointerInScrollNav)
            {
                UpdateScrollButtonsVisibility();
            }
            SyncActiveTurnDotFromViewport();
            return;
        }

        if (!_isAutoScrollPinned)
        {
            StopSmoothScrollChase();
        }

        SyncActiveTurnDotFromViewport();

        // Hanya tampilkan tombol saat user benar-benar melakukan scroll manual
        _isScrollNavActive = true;
        UpdateScrollButtonsVisibility();
        ScheduleHideScrollButtons();

        // Reverse Infinite Scroll: muat batch pesan lama otomatis saat user scroll manual ke dekat atas
        if (Vm is { } vm &&
            (Environment.TickCount64 - _lastEarlierLoadCompletedTickMs) >= 350 &&
            ChatMessageWindowHelper.ShouldTriggerLoadEarlier(
                sv.Offset.Y,
                e.OffsetDelta.Y,
                vm.HasEarlierMessages,
                vm.IsLoadingEarlierMessages,
                isManualScroll))
        {
            _ = TriggerLoadEarlierMessagesAsync();
        }
    }

    private void HideTurnNavPreview()
    {
        _isPointerInTurnNavDot = false;
        _isPointerInTurnNavCard = false;
        _isFocusInTurnNavDot = false;
        _isFocusInTurnNavCard = false;
        _turnNavCloseVersion++;
        _turnNavCloseTimer?.Stop();

        if (_hoveredTurnDot is not null)
        {
            _hoveredTurnDot.IsHovered = false;
            _hoveredTurnDot = null;
        }
        if (TurnNavPreviewCard is not null)
        {
            TurnNavPreviewCard.IsVisible = false;
            TurnNavPreviewCard.IsHitTestVisible = false;
        }
        if (TurnGroupItemsControl is not null)
        {
            TurnGroupItemsControl.ItemsSource = null;
        }
    }

    private void ScheduleHideTurnNavPreview()
    {
        _scheduledTurnNavCloseVersion = ++_turnNavCloseVersion;
        if (_turnNavCloseTimer is null)
        {
            _turnNavCloseTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(180)
            };
            _turnNavCloseTimer.Tick += (_, _) =>
            {
                _turnNavCloseTimer.Stop();
                if (_turnNavCloseVersion != _scheduledTurnNavCloseVersion ||
                    _isPointerInTurnNavDot ||
                    _isPointerInTurnNavCard ||
                    _isFocusInTurnNavDot ||
                    _isFocusInTurnNavCard)
                {
                    return;
                }
                HideTurnNavPreview();
            };
        }

        _turnNavCloseTimer.Stop();
        _turnNavCloseTimer.Start();
    }

    private void ShowTurnNavPreview(Control btn, ChatTurnNavDotViewModel dot)
    {
        if (_hoveredTurnDot is not null && !ReferenceEquals(_hoveredTurnDot, dot))
        {
            _hoveredTurnDot.IsHovered = false;
        }
        dot.IsHovered = true;
        _hoveredTurnDot = dot;

        double estimatedCardHeight;
        var maxAvailableWidth = ChatCanvasGrid.Bounds.Width > 0
            ? Math.Max(200.0, ChatCanvasGrid.Bounds.Width - 38.0)
            : 348.0;
        TurnNavPreviewCard.IsHitTestVisible = true;
        if (dot.IsGroup)
        {
            SingleTurnPreviewButton.IsVisible = false;
            GroupTurnsMenuPanel.IsVisible = true;
            TurnNavPreviewCard.Width = Math.Min(348.0, maxAvailableWidth);

            TurnGroupTitle.Text = dot.GroupTitle;
            TurnGroupSubtitle.Text = dot.GroupSubtitle;
            TurnGroupItemsControl.ItemsSource = dot.Turns;
            TurnGroupScrollViewer.Offset = new Vector(0, 0);
            estimatedCardHeight = Math.Min(350.0, 74.0 + dot.Turns.Count * 30.0);
        }
        else
        {
            GroupTurnsMenuPanel.IsVisible = false;
            SingleTurnPreviewButton.IsVisible = true;
            Avalonia.Automation.AutomationProperties.SetName(SingleTurnPreviewButton, dot.AccessibleName);
            TurnGroupItemsControl.ItemsSource = null;
            TurnNavPreviewCard.Width = Math.Min(284.0, maxAvailableWidth);

            TurnPreviewTitle.Text = dot.PromptTitle;
            TurnPreviewSnippet.Text = dot.AssistantSnippet;
            TurnPreviewSnippet.IsVisible = dot.HasAssistantSnippet;
            TurnPreviewCounter.Text = dot.CounterText;
            TurnPreviewTime.Text = dot.TimeText;
            estimatedCardHeight = 116.0;
        }

        var dotCenterY = btn.TranslatePoint(new Point(0, btn.Bounds.Height / 2.0), ChatCanvasGrid)?.Y
                           ?? (ChatCanvasGrid.Bounds.Height / 2.0);
        var maxTop = Math.Max(12.0, ChatCanvasGrid.Bounds.Height - estimatedCardHeight - 12.0);
        var top = Math.Clamp(dotCenterY - estimatedCardHeight / 2.0, 12.0, maxTop);
        TurnNavPreviewCard.Margin = new Thickness(26, top, 0, 0);
        TurnNavPreviewCard.IsVisible = true;
    }

    private void OnTurnDotPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not Control btn || btn.Tag is not ChatTurnNavDotViewModel dot)
        {
            return;
        }

        _isPointerInTurnNavDot = true;
        _turnNavCloseVersion++;
        _turnNavCloseTimer?.Stop();
        ShowTurnNavPreview(btn, dot);
    }

    private void OnTurnDotGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (sender is not Control btn || btn.Tag is not ChatTurnNavDotViewModel dot)
        {
            return;
        }

        _isFocusInTurnNavDot = true;
        _turnNavCloseVersion++;
        _turnNavCloseTimer?.Stop();
        ShowTurnNavPreview(btn, dot);
    }

    private void OnTurnDotLostFocus(object? sender, FocusChangedEventArgs e)
    {
        _isFocusInTurnNavDot = false;
        ScheduleHideTurnNavPreview();
    }

    private void OnTurnNavCardGotFocus(object? sender, FocusChangedEventArgs e)
    {
        _isFocusInTurnNavCard = true;
        _turnNavCloseVersion++;
        _turnNavCloseTimer?.Stop();
    }

    private void OnTurnNavCardLostFocus(object? sender, FocusChangedEventArgs e)
    {
        _isFocusInTurnNavCard = false;
        ScheduleHideTurnNavPreview();
    }

    private void OnTurnDotPointerExited(object? sender, PointerEventArgs e)
    {
        _isPointerInTurnNavDot = false;
        // Pertahankan kartu preview maupun menu grup selama jeda agar kursor sempat berpindah dan mengklik
        ScheduleHideTurnNavPreview();
    }

    private void OnSingleTurnPreviewClick(object? sender, RoutedEventArgs e)
    {
        if (_hoveredTurnDot is { } dot)
        {
            var target = dot.ActiveOrFirstTurn;
            NavigateToTurn(target.UserMessageIndex, target.UserMessageId);
        }
    }

    private void OnTurnNavCardPointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerInTurnNavCard = true;
        _turnNavCloseVersion++;
        _turnNavCloseTimer?.Stop();
    }

    private void OnTurnNavCardPointerExited(object? sender, PointerEventArgs e)
    {
        _isPointerInTurnNavCard = false;
        ScheduleHideTurnNavPreview();
    }

    private void OnTurnGroupMenuItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control btn || btn.Tag is not ChatTurnNavMenuItemViewModel item)
        {
            return;
        }

        NavigateToTurn(item.UserMessageIndex, item.UserMessageId);
    }

    private void OnTurnDotClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control btn || btn.Tag is not ChatTurnNavDotViewModel dot)
        {
            return;
        }

        var target = dot.ActiveOrFirstTurn;
        NavigateToTurn(target.UserMessageIndex, target.UserMessageId);
    }

    private void NavigateToTurn(int userMessageIndex, string userMessageId)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        HideTurnNavPreview();
        StopSmoothScrollChase();
        _isAutoScrollPinned = false;
        _lastUserScrollInputTickMs = Environment.TickCount64;

        vm.EnsureMessageIndexLoaded(userMessageIndex);
        vm.SetActiveTurnByMessageId(userMessageId);
        ScrollToMessageById(userMessageId);
    }

    private void ScrollToMessageById(string messageId)
    {
        if (_chatScrollViewer is not { } sv || Vm is not { } vm)
        {
            return;
        }

        void TryScrollOnce()
        {
            var idx = -1;
            for (var i = 0; i < vm.Messages.Count; i++)
            {
                if (string.Equals(vm.Messages[i].Model.Id, messageId, StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }
            if (idx < 0) return;

            MessagesItemsControl.UpdateLayout();
            var container = GetMessageContainer(idx);
            if (container is null || sv.Content is not Visual contentVisual) return;

            var pt = container.TranslatePoint(new Point(0, 0), contentVisual);
            if (pt is not { } pos) return;

            var maxOffset = Math.Max(0.0, sv.Extent.Height - sv.Viewport.Height);
            var targetY = Math.Clamp(pos.Y - 12.0, 0.0, maxOffset);
            SetProgrammaticScrollOffset(sv, targetY);
            UpdateScrollButtonsVisibility();
        }

        TryScrollOnce();
        // Jadwalkan pass kedua setelah layout selesai agar tinggi pesan lama yang baru disisipkan akurat
        Dispatcher.UIThread.Post(TryScrollOnce, DispatcherPriority.Render);
    }

    private Control? GetMessageContainer(int index)
    {
        if (MessagesItemsControl.ContainerFromIndex(index) is Control direct)
        {
            return direct;
        }

        var presenter = MessagesItemsControl.GetVisualDescendants().OfType<ItemsPresenter>().FirstOrDefault();
        if (presenter?.Panel is { } panel && index >= 0 && index < panel.Children.Count)
        {
            return panel.Children[index];
        }

        return null;
    }

    private void SyncActiveTurnDotFromViewport()
    {
        if (_chatScrollViewer is not { } sv || Vm is not { HasTurnNavDots: true } vm)
        {
            return;
        }

        var maxOffset = Math.Max(0.0, sv.Extent.Height - sv.Viewport.Height);
        if (maxOffset <= 48.0 || maxOffset - sv.Offset.Y <= 24.0)
        {
            vm.SetActiveTurnByMessageId(vm.TurnNavDots[^1].LastUserMessageId);
            return;
        }

        if (sv.Content is not Visual contentVisual)
        {
            return;
        }

        var probeY = sv.Offset.Y + Math.Min(120.0, sv.Viewport.Height * 0.25);
        string? activeUserId = null;
        for (var i = 0; i < vm.Messages.Count; i++)
        {
            var msg = vm.Messages[i];
            if (!msg.IsUser) continue;

            var container = GetMessageContainer(i);
            var pos = container?.TranslatePoint(new Point(0, 0), contentVisual);
            if (pos is not { } pt) continue;

            if (pt.Y <= probeY)
            {
                activeUserId = msg.Model.Id;
            }
            else
            {
                if (activeUserId is null)
                {
                    activeUserId = msg.Model.Id;
                }
                break;
            }
        }

        if (activeUserId is not null)
        {
            vm.SetActiveTurnByMessageId(activeUserId);
        }
    }

    private void OnScrollNavPointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerInScrollNav = true;
        _scrollNavHideVersion++;
        _scrollNavHideTimer?.Stop();
    }

    private void OnScrollNavPointerExited(object? sender, PointerEventArgs e)
    {
        _isPointerInScrollNav = false;
        ScheduleHideScrollButtons();
    }

    private void UpdateScrollButtonsVisibility()
    {
        if (_chatScrollViewer is not { } sv) return;
        var (showUp, showDown) = ChatScrollVisibilityHelper.Compute(
            sv.Offset.Y,
            sv.Extent.Height,
            sv.Viewport.Height,
            _isScrollNavActive || _isPointerInScrollNav);

        ApplyScrollButtonState(ScrollUpButton, showUp, -6);
        ApplyScrollButtonState(ScrollDownButton, showDown, 6);
    }

    private static void ApplyScrollButtonState(Button button, bool show, double hiddenOffsetY)
    {
        button.Opacity = show ? 1.0 : 0.0;
        button.IsHitTestVisible = show;
        button.RenderTransform = TransformOperations.Parse(show ? "translateY(0px)" : $"translateY({hiddenOffsetY}px)");
    }

    private void ScheduleHideScrollButtons()
    {
        _scheduledScrollNavHideVersion = ++_scrollNavHideVersion;
        if (_scrollNavHideTimer is null)
        {
            _scrollNavHideTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(1800), DispatcherPriority.Background, (_, _) =>
            {
                _scrollNavHideTimer?.Stop();
                if (_scrollNavHideVersion == _scheduledScrollNavHideVersion && VisualRoot is not null && !_isPointerInScrollNav)
                {
                    _isScrollNavActive = false;
                    ApplyScrollButtonState(ScrollUpButton, false, -6);
                    ApplyScrollButtonState(ScrollDownButton, false, 6);
                }
            });
        }
        _scrollNavHideTimer.Stop();
        _scrollNavHideTimer.Start();
    }

    private void OnModelSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        CloseModelHoverPopups();
    }

    private void OnModelListScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.OffsetDelta.Y) > 0.5 || Math.Abs(e.OffsetDelta.X) > 0.5)
        {
            CloseModelHoverPopups();
        }
    }

    private void CloseModelHoverPopups()
    {
        _isPointerInOrchestratorArea = false;
        _isPointerInEffortArea = false;
        _orchestratorHoverCloseVersion++;
        _effortHoverCloseVersion++;
        _orchestratorCloseTimer?.Stop();
        _effortCloseTimer?.Stop();
        OrchestratorHoverPopup.IsOpen = false;
        EffortHoverPopup.IsOpen = false;
        OrchestratorHoverPopup.PlacementTarget = ModelListScrollViewer;
        EffortHoverPopup.PlacementTarget = ModelListScrollViewer;
    }

    private void OnModelFlyoutOpened(object? sender, EventArgs e)
    {
        if (Vm is null) return;
        Vm.IsModelSearchOpen = true;
        if (string.IsNullOrWhiteSpace(Vm.ModelSearchQuery))
        {
            Vm.CollapseAllModelGroups();
        }
        Dispatcher.UIThread.Post(() => ModelSearchBox.Focus());
    }

    private void OnModelFlyoutClosed(object? sender, EventArgs e)
    {
        _isPointerInUsageArea = false;
        _isPointerInOrchestratorArea = false;
        _isPointerInEffortArea = false;
        _orchestratorCloseTimer?.Stop();
        _effortCloseTimer?.Stop();
        _usageCloseTimer?.Stop();
        UsageHoverPopup.IsOpen = false;
        OrchestratorHoverPopup.IsOpen = false;
        EffortHoverPopup.IsOpen = false;
        // Lepas referensi Button item lama agar dapat di-GC setelah ModelGroups di-rebuild
        OrchestratorHoverPopup.PlacementTarget = ModelListScrollViewer;
        EffortHoverPopup.PlacementTarget = ModelListScrollViewer;
    }

    private void OnModelSearchToggleClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        Vm.IsModelSearchOpen = true;
        Dispatcher.UIThread.Post(() =>
        {
            ModelSearchBox.Focus();
            ModelSearchBox.SelectAll();
        });
    }

    private void OnModelItemSelectedClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ModelListItemViewModel item } && Vm is not null)
        {
            Vm.SelectModelWithEffort(item.Model, item.ActiveEffort);
            OrchestratorHoverPopup.IsOpen = false;
            EffortHoverPopup.IsOpen = false;
            UsageHoverPopup.IsOpen = false;
            ModelSelectorButton.Flyout?.Hide();
        }
    }

    private void OnModelRowPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Button { Tag: ModelListItemViewModel item } && Vm is not null)
        {
            _isPointerInUsageArea = false;
            UsageHoverPopup.IsOpen = false;

            if (item.IsOrchestratorGroup)
            {
                _isPointerInEffortArea = false;
                _effortCloseTimer?.Stop();
                EffortHoverPopup.IsOpen = false;

                _isPointerInOrchestratorArea = true;
                _orchestratorHoverCloseVersion++;
                _orchestratorCloseTimer?.Stop();
                Vm.PrepareOrchestratorHover(item);
                OrchestratorHoverPopup.PlacementTarget = (Control)sender;
                OrchestratorHoverPopup.IsOpen = true;
                return;
            }

            _isPointerInOrchestratorArea = false;
            _orchestratorCloseTimer?.Stop();
            OrchestratorHoverPopup.IsOpen = false;

            if (!item.HasMultipleEfforts)
            {
                _isPointerInEffortArea = false;
                _effortCloseTimer?.Stop();
                EffortHoverPopup.IsOpen = false;
                return;
            }

            _isPointerInEffortArea = true;
            _effortHoverCloseVersion++;
            _effortCloseTimer?.Stop();
            Vm.PrepareEffortHover(item);
            EffortHoverPopup.PlacementTarget = (Control)sender;
            EffortHoverPopup.IsOpen = true;
        }
    }

    private void OnModelRowPointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is Button { Tag: ModelListItemViewModel { IsOrchestratorGroup: true } })
        {
            ScheduleCloseOrchestratorPopup();
        }
        else
        {
            ScheduleCloseEffortPopup();
        }
    }

    private void OnOrchestratorPopupPointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerInOrchestratorArea = true;
        _orchestratorHoverCloseVersion++;
        _orchestratorCloseTimer?.Stop();
    }

    private void OnOrchestratorPopupPointerExited(object? sender, PointerEventArgs e)
    {
        ScheduleCloseOrchestratorPopup();
    }

    private void OnOrchestratorSubModelClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ModelListItemViewModel subItem } && Vm is not null)
        {
            Vm.SelectModelWithEffort(subItem.Model, subItem.ActiveEffort);
            _isPointerInOrchestratorArea = false;
            _isPointerInEffortArea = false;
            OrchestratorHoverPopup.IsOpen = false;
            EffortHoverPopup.IsOpen = false;
            UsageHoverPopup.IsOpen = false;
            ModelSelectorButton.Flyout?.Hide();
        }
    }

    private void OnOrchestratorSubModelPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Button { Tag: ModelListItemViewModel subItem } && Vm is not null)
        {
            _isPointerInOrchestratorArea = true;
            _orchestratorHoverCloseVersion++;
            _orchestratorCloseTimer?.Stop();

            if (!subItem.HasMultipleEfforts)
            {
                _isPointerInEffortArea = false;
                _effortCloseTimer?.Stop();
                EffortHoverPopup.IsOpen = false;
                return;
            }

            _isPointerInEffortArea = true;
            _effortHoverCloseVersion++;
            _effortCloseTimer?.Stop();
            Vm.PrepareEffortHover(subItem);
            EffortHoverPopup.PlacementTarget = (Control)sender;
            EffortHoverPopup.IsOpen = true;
        }
    }

    private void OnOrchestratorSubModelPointerExited(object? sender, PointerEventArgs e)
    {
        ScheduleCloseEffortPopup();
        ScheduleCloseOrchestratorPopup();
    }

    private void OnEffortPopupPointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerInEffortArea = true;
        _effortHoverCloseVersion++;
        _effortCloseTimer?.Stop();
        if (OrchestratorHoverPopup.IsOpen)
        {
            _isPointerInOrchestratorArea = true;
            _orchestratorHoverCloseVersion++;
            _orchestratorCloseTimer?.Stop();
        }
    }

    private void OnEffortPopupPointerExited(object? sender, PointerEventArgs e)
    {
        ScheduleCloseEffortPopup();
        if (OrchestratorHoverPopup.IsOpen)
        {
            ScheduleCloseOrchestratorPopup();
        }
    }

    private void OnEffortOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: EffortOptionViewModel option } && Vm?.HoveredModelForEffort is { } item)
        {
            Vm.SelectModelWithEffort(item.Model, option.Effort);
            _isPointerInOrchestratorArea = false;
            _isPointerInEffortArea = false;
            OrchestratorHoverPopup.IsOpen = false;
            EffortHoverPopup.IsOpen = false;
            UsageHoverPopup.IsOpen = false;
            ModelSelectorButton.Flyout?.Hide();
        }
    }

    private void ScheduleCloseOrchestratorPopup()
    {
        _isPointerInOrchestratorArea = false;
        _scheduledOrchestratorCloseVersion = ++_orchestratorHoverCloseVersion;
        if (_orchestratorCloseTimer is null)
        {
            _orchestratorCloseTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) =>
            {
                _orchestratorCloseTimer?.Stop();
                if (_orchestratorHoverCloseVersion == _scheduledOrchestratorCloseVersion &&
                    VisualRoot is not null && !_isPointerInOrchestratorArea && !_isPointerInEffortArea)
                {
                    OrchestratorHoverPopup.IsOpen = false;
                }
            });
        }
        _orchestratorCloseTimer.Stop();
        _orchestratorCloseTimer.Start();
    }

    private void ScheduleCloseEffortPopup()
    {
        _isPointerInEffortArea = false;
        _scheduledEffortCloseVersion = ++_effortHoverCloseVersion;
        if (_effortCloseTimer is null)
        {
            _effortCloseTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(180), DispatcherPriority.Background, (_, _) =>
            {
                _effortCloseTimer?.Stop();
                if (_effortHoverCloseVersion == _scheduledEffortCloseVersion &&
                    VisualRoot is not null && !_isPointerInEffortArea)
                {
                    EffortHoverPopup.IsOpen = false;
                    if (!_isPointerInOrchestratorArea)
                    {
                        OrchestratorHoverPopup.IsOpen = false;
                    }
                }
            });
        }
        _effortCloseTimer.Stop();
        _effortCloseTimer.Start();
    }

    private void OnOpenUsageFromModelFlyoutClick(object? sender, RoutedEventArgs e)
    {
        OrchestratorHoverPopup.IsOpen = false;
        EffortHoverPopup.IsOpen = false;
        UsageHoverPopup.IsOpen = false;
        ModelSelectorButton.Flyout?.Hide();
        Vm?.OpenSettingsCommand.Execute("Usage");
    }

    private void OnOpenActiveSettingsFromModelFlyoutClick(object? sender, RoutedEventArgs e)
    {
        var tab = Vm?.ActiveAccountSettingsTab ?? "Accounts";
        OrchestratorHoverPopup.IsOpen = false;
        EffortHoverPopup.IsOpen = false;
        UsageHoverPopup.IsOpen = false;
        ModelSelectorButton.Flyout?.Hide();
        Vm?.OpenSettingsCommand.Execute(tab);
    }

    private void OnOpenProvidersFromModelFlyoutClick(object? sender, RoutedEventArgs e)
    {
        OrchestratorHoverPopup.IsOpen = false;
        EffortHoverPopup.IsOpen = false;
        UsageHoverPopup.IsOpen = false;
        ModelSelectorButton.Flyout?.Hide();
        Vm?.OpenSettingsCommand.Execute("Providers");
    }

    private void OnViewUsagePointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerInOrchestratorArea = false;
        _isPointerInEffortArea = false;
        OrchestratorHoverPopup.IsOpen = false;
        EffortHoverPopup.IsOpen = false;
        _isPointerInUsageArea = true;
        _usageHoverCloseVersion++;
        _usageCloseTimer?.Stop();
        Vm?.OnHoverUsageTriggered();
        UsageHoverPopup.IsOpen = true;
    }

    private void OnViewUsagePointerExited(object? sender, PointerEventArgs e)
    {
        ScheduleCloseUsagePopup();
    }

    private void OnUsagePopupPointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerInUsageArea = true;
        _usageHoverCloseVersion++;
        _usageCloseTimer?.Stop();
    }

    private void OnUsagePopupPointerExited(object? sender, PointerEventArgs e)
    {
        ScheduleCloseUsagePopup();
    }

    private void ScheduleCloseUsagePopup()
    {
        _isPointerInUsageArea = false;
        _scheduledUsageCloseVersion = ++_usageHoverCloseVersion;
        if (_usageCloseTimer is null)
        {
            _usageCloseTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(180), DispatcherPriority.Background, (_, _) =>
            {
                _usageCloseTimer?.Stop();
                if (_usageHoverCloseVersion == _scheduledUsageCloseVersion &&
                    VisualRoot is not null && !_isPointerInUsageArea)
                {
                    UsageHoverPopup.IsOpen = false;
                }
            });
        }
        _usageCloseTimer.Stop();
        _usageCloseTimer.Start();
    }
}
