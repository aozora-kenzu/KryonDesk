using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Transformation;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using KryonDesk.App.ViewModels;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Models;

namespace KryonDesk.App.Views;

public sealed partial class ChatView : UserControl
{
    private bool _isPointerInUsageArea;
    private int _usageHoverCloseVersion;
    private bool _isPointerInEffortArea;
    private int _effortHoverCloseVersion;
    private bool _isScrollNavActive;
    private bool _isPointerInScrollNav;
    private int _scrollNavHideVersion;

    public ChatView()
    {
        InitializeComponent();
        // Gunakan Tunneling agar Enter mengirim pesan sebelum TextBox AcceptsReturn menelannya sebagai newline
        PromptBox.AddHandler(InputElement.KeyDownEvent, OnPromptPreviewKeyDown, RoutingStrategies.Tunnel);
        ChatScrollViewer.ScrollChanged += OnChatScrollChanged;
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    private void OnPromptPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;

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

    private void OnSelectLocalHostClick(object? sender, RoutedEventArgs e)
    {
        HostSelectorButton.Flyout?.Hide();
        Vm?.SelectLocalHostCommand.Execute(null);
    }

    private void OnSelectSshHostClick(object? sender, RoutedEventArgs e)
    {
        HostSelectorButton.Flyout?.Hide();
        if (sender is Button { Tag: SshHostConfig host })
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
        ProjectSelectorButton.Flyout?.Hide();
        if (sender is Button { Tag: ProjectItem proj })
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
        BranchSelectorButton.Flyout?.Hide();
        if (sender is Button { Tag: string branch })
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
        AddContextButton.Flyout?.Hide();
        if (sender is Button { Tag: string prefix })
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
        WorkspaceModeButton.Flyout?.Hide();
        if (sender is Button { Tag: string mode })
        {
            Vm?.SetWorkspaceModeCommand.Execute(mode);
        }
    }

    private void OnSelectPermissionClick(object? sender, RoutedEventArgs e)
    {
        PermissionSelectorButton.Flyout?.Hide();
        if (sender is Button { Tag: string mode })
        {
            Vm?.SetPermissionModeCommand.Execute(mode);
        }
    }

    private async void OnAttachFilesClick(object? sender, RoutedEventArgs e)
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

    private async void OnAttachFolderClick(object? sender, RoutedEventArgs e)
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

    private async void OnCopyMessageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string text })
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is not null)
            {
                await top.Clipboard.SetTextAsync(text);
                Vm?.ShowToast("Copied response to clipboard.", "success");
            }
        }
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
        ChatScrollViewer.ScrollToHome();
        UpdateScrollButtonsVisibility();
    }

    private void OnScrollBottomClick(object? sender, RoutedEventArgs e)
    {
        ChatScrollViewer.ScrollToEnd();
        UpdateScrollButtonsVisibility();
    }

    private void OnChatScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        var maxOffset = ChatScrollViewer.Extent.Height - ChatScrollViewer.Viewport.Height;
        if (maxOffset <= 48.0)
        {
            _isScrollNavActive = false;
            ApplyScrollButtonState(ScrollUpButton, false, -6);
            ApplyScrollButtonState(ScrollDownButton, false, 6);
            return;
        }

        // Hanya tampilkan tombol saat user benar-benar melakukan scroll, bukan saat konten baru bertambah 1 balasan pendek
        if (Math.Abs(e.OffsetDelta.Y) > 0.5)
        {
            _isScrollNavActive = true;
            UpdateScrollButtonsVisibility();
            ScheduleHideScrollButtons();
        }
        else if (_isScrollNavActive || _isPointerInScrollNav)
        {
            UpdateScrollButtonsVisibility();
        }
    }

    private void OnScrollNavPointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerInScrollNav = true;
        _scrollNavHideVersion++;
    }

    private void OnScrollNavPointerExited(object? sender, PointerEventArgs e)
    {
        _isPointerInScrollNav = false;
        ScheduleHideScrollButtons();
    }

    private void UpdateScrollButtonsVisibility()
    {
        var (showUp, showDown) = ChatScrollVisibilityHelper.Compute(
            ChatScrollViewer.Offset.Y,
            ChatScrollViewer.Extent.Height,
            ChatScrollViewer.Viewport.Height,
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
        var version = ++_scrollNavHideVersion;
        _ = Task.Run(async () =>
        {
            await Task.Delay(1800);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_isPointerInScrollNav && version == _scrollNavHideVersion)
                {
                    _isScrollNavActive = false;
                    ApplyScrollButtonState(ScrollUpButton, false, -6);
                    ApplyScrollButtonState(ScrollDownButton, false, 6);
                }
            });
        });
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
        _isPointerInEffortArea = false;
        UsageHoverPopup.IsOpen = false;
        EffortHoverPopup.IsOpen = false;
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

            _isPointerInEffortArea = true;
            _effortHoverCloseVersion++;
            Vm.PrepareEffortHover(item);
            EffortHoverPopup.PlacementTarget = (Control)sender;
            EffortHoverPopup.IsOpen = true;
        }
    }

    private void OnModelRowPointerExited(object? sender, PointerEventArgs e)
    {
        ScheduleCloseEffortPopup();
    }

    private void OnEffortPopupPointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerInEffortArea = true;
        _effortHoverCloseVersion++;
    }

    private void OnEffortPopupPointerExited(object? sender, PointerEventArgs e)
    {
        ScheduleCloseEffortPopup();
    }

    private void OnEffortOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: EffortOptionViewModel option } && Vm?.HoveredModelForEffort is { } item)
        {
            Vm.SelectModelWithEffort(item.Model, option.Effort);
            _isPointerInEffortArea = false;
            EffortHoverPopup.IsOpen = false;
            UsageHoverPopup.IsOpen = false;
            ModelSelectorButton.Flyout?.Hide();
        }
    }

    private void ScheduleCloseEffortPopup()
    {
        _isPointerInEffortArea = false;
        var version = ++_effortHoverCloseVersion;
        _ = Task.Run(async () =>
        {
            await Task.Delay(180);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_isPointerInEffortArea && version == _effortHoverCloseVersion)
                {
                    EffortHoverPopup.IsOpen = false;
                }
            });
        });
    }

    private void OnOpenUsageFromModelFlyoutClick(object? sender, RoutedEventArgs e)
    {
        EffortHoverPopup.IsOpen = false;
        UsageHoverPopup.IsOpen = false;
        ModelSelectorButton.Flyout?.Hide();
        Vm?.OpenSettingsCommand.Execute("Usage");
    }

    private void OnOpenProvidersFromModelFlyoutClick(object? sender, RoutedEventArgs e)
    {
        EffortHoverPopup.IsOpen = false;
        UsageHoverPopup.IsOpen = false;
        ModelSelectorButton.Flyout?.Hide();
        Vm?.OpenSettingsCommand.Execute("Providers");
    }

    private void OnViewUsagePointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerInEffortArea = false;
        EffortHoverPopup.IsOpen = false;
        _isPointerInUsageArea = true;
        _usageHoverCloseVersion++;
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
    }

    private void OnUsagePopupPointerExited(object? sender, PointerEventArgs e)
    {
        ScheduleCloseUsagePopup();
    }

    private void ScheduleCloseUsagePopup()
    {
        _isPointerInUsageArea = false;
        var version = ++_usageHoverCloseVersion;
        _ = Task.Run(async () =>
        {
            await Task.Delay(180);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_isPointerInUsageArea && version == _usageHoverCloseVersion)
                {
                    UsageHoverPopup.IsOpen = false;
                }
            });
        });
    }
}
