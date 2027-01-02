using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Agy;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Copilot;
using KryonDesk.Core.Git;
using KryonDesk.Core.Mcp;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // ==================== Navigation & Shell Commands ====================

    [RelayCommand]
    private void ToggleSidebar()
    {
        IsSidebarVisible = !IsSidebarVisible;
        _settings.SidebarVisible = IsSidebarVisible;
        _store.SaveSettings(_settings);
    }

    [RelayCommand]
    private void ToggleRightPanel(string? tab)
    {
        if (string.IsNullOrWhiteSpace(tab))
        {
            IsRightPanelVisible = !IsRightPanelVisible;
        }
        else if (IsRightPanelVisible && RightPanelTab == tab)
        {
            IsRightPanelVisible = false;
        }
        else
        {
            RightPanelTab = tab;
            IsRightPanelVisible = true;
        }
        _settings.RightPanelVisible = IsRightPanelVisible;
        _store.SaveSettings(_settings);
    }

    [RelayCommand]
    private void SelectRightPanelTab(string tab)
    {
        RightPanelTab = tab;
        IsRightPanelVisible = true;
        _settings.RightPanelVisible = true;
        _store.SaveSettings(_settings);
    }

    private void UpsertSessionDiff(FileDiffRecord diff)
    {
        var normalized = (diff.RelativePath ?? string.Empty).Replace('\\', '/');
        diff.RelativePath = normalized;
        for (var i = 0; i < SessionDiffFiles.Count; i++)
        {
            if (SessionDiffFiles[i].RelativePath.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                SessionDiffFiles[i] = diff;
                OnPropertyChanged(nameof(HasSessionDiffs));
                return;
            }
        }
        SessionDiffFiles.Add(diff);
        OnPropertyChanged(nameof(HasSessionDiffs));
    }

    [RelayCommand]
    private void OpenView(string view)
    {
        ActiveView = view;
    }

    private void PruneNavigationStacks()
    {
        _navBackStack.RemoveAll(id => _deletedConversationIds.Contains(id) || !_conversations.Any(c => c.Id == id));
        _navForwardStack.RemoveAll(id => _deletedConversationIds.Contains(id) || !_conversations.Any(c => c.Id == id));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    [RelayCommand]
    private void NewConversation(ProjectItem? project = null)
        => NewConversationCore(project, clearProject: false);

    private void NewConversationCore(ProjectItem? project, bool clearProject)
    {
        DetachActiveGenerationForConversationSwitch();
        IsRewindModalOpen = false;
        if (_activeConversation.Messages.Count > 0 &&
            !_deletedConversationIds.Contains(_activeConversation.Id) &&
            _conversations.Any(c => c.Id == _activeConversation.Id))
        {
            _navBackStack.Add(_activeConversation.Id);
            _navForwardStack.Clear();
        }
        _sessionApprovedTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var targetProject = clearProject ? null : (project ?? SelectedProject);
        _activeConversation = CreateFreshConversation(targetProject);

        if (clearProject)
        {
            _isLoadingConversation = true;
            try
            {
                SelectedProject = null;
                SelectedHostMode = HostMode.Local;
                SelectedSshHost = null;
                _activeConversation.HostMode = HostMode.Local;
                _activeConversation.SshHostId = null;
            }
            finally
            {
                _isLoadingConversation = false;
            }
        }
        else if (project is not null)
        {
            SelectedProject = project;
            if (project.HostMode == HostMode.Ssh)
            {
                SelectedHostMode = HostMode.Ssh;
                SelectedSshHost = _sshHosts.FirstOrDefault(h => h.Id == project.SshHostId);
                _activeConversation.HostMode = HostMode.Ssh;
                _activeConversation.SshHostId = project.SshHostId;
            }
            else
            {
                SelectedHostMode = HostMode.Local;
                _activeConversation.HostMode = HostMode.Local;
                _activeConversation.SshHostId = null;
            }
        }

        ClearMessagesAndDispose();
        SessionDiffFiles.Clear();
        SelectedDiffFile = null;
        OnPropertyChanged(nameof(HasSessionDiffs));
        ClearAttachmentsAndDispose();
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(GreetingText));
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        UpdateContextRing();
        ActiveView = "Chat";
        RebuildSidebarCollections();
        // Reset state scroll & hover card pada ChatView agar tidak menyisakan state percakapan lama
        ScrollToBottomRequested?.Invoke(true);
    }

    private void ClearMessagesAndDispose()
    {
        _earlierLoadVersion++;
        _loadedMessageStartIndex = 0;
        IsLoadingEarlierMessages = false;
        ChatMessageWindowHelper.ClearAndDispose(Messages);
        NotifyMessageWindowChanged();
        RefreshTurnNavDots();
    }

    private void PopulateWindowedMessages(ConversationRecord record)
    {
        ClearMessagesAndDispose();
        SessionDiffFiles.Clear();

        // Kumpulkan semua diff sesi agar panel Review Diff tetap lengkap meski pesan lama belum dimuat ke UI
        foreach (var msg in record.Messages)
        {
            foreach (var d in msg.FileDiffs)
            {
                UpsertSessionDiff(d);
            }
        }

        var startIdx = ChatMessageWindowHelper.ComputeInitialWindowStart(record.Messages.Count);
        _loadedMessageStartIndex = startIdx;
        for (var i = startIdx; i < record.Messages.Count; i++)
        {
            var vm = new ChatMessageViewModel(record.Messages[i], _store.Paths.DataDirectory) { IsTimelineExpanded = false };
            Messages.Add(vm);
        }

        NotifyMessageWindowChanged();
        RefreshTurnNavDots();
    }

    public async Task<int> LoadEarlierMessagesAsync(Action<Action>? executeWithAnchor = null)
    {
        if (IsLoadingEarlierMessages || _loadedMessageStartIndex <= 0)
        {
            return 0;
        }

        var targetConversation = _activeConversation;
        var loadVersion = ++_earlierLoadVersion;
        IsLoadingEarlierMessages = true;

        try
        {
            // Jeda singkat agar indikator loading sempat tampil halus sebelum batch pesan lama disisipkan di atas
            await Task.Delay(180);

            if (loadVersion != _earlierLoadVersion ||
                !ReferenceEquals(_activeConversation, targetConversation) ||
                _loadedMessageStartIndex <= 0)
            {
                return 0;
            }

            var (newStart, count) = ChatMessageWindowHelper.ComputePrependRange(_loadedMessageStartIndex);
            if (count <= 0)
            {
                return 0;
            }

            var maxIndex = Math.Min(targetConversation.Messages.Count, newStart + count);
            var batch = new List<ChatMessageViewModel>(Math.Max(0, maxIndex - newStart));
            for (var i = newStart; i < maxIndex; i++)
            {
                batch.Add(new ChatMessageViewModel(targetConversation.Messages[i], _store.Paths.DataDirectory)
                {
                    IsTimelineExpanded = false
                });
            }

            if (batch.Count == 0)
            {
                return 0;
            }

            var applied = false;
            try
            {
                void ApplyPrepend()
                {
                    for (var i = 0; i < batch.Count; i++)
                    {
                        Messages.Insert(i, batch[i]);
                    }
                    applied = true;
                    _loadedMessageStartIndex = newStart;
                    IsLoadingEarlierMessages = false;
                    NotifyMessageWindowChanged();
                }

                if (executeWithAnchor is not null)
                {
                    executeWithAnchor(ApplyPrepend);
                }
                else
                {
                    ApplyPrepend();
                }
            }
            finally
            {
                // Jika prepend gagal atau tidak tereksekusi, pastikan seluruh VM/Bitmap di batch tetap di-dispose
                if (!applied)
                {
                    ChatMessageWindowHelper.ClearAndDispose(batch);
                }
            }

            return applied ? batch.Count : 0;
        }
        finally
        {
            if (loadVersion == _earlierLoadVersion && IsLoadingEarlierMessages)
            {
                IsLoadingEarlierMessages = false;
            }
        }
    }

    public int TrimMessageWindowIfNeeded(bool isAutoScrollPinned, bool forceToTarget = false)
    {
        var trimCount = ChatMessageWindowHelper.ComputeTrimCount(
            Messages.Count,
            isAutoScrollPinned,
            IsGenerating,
            IsLoadingEarlierMessages,
            forceToTarget);
        if (trimCount <= 0)
        {
            return 0;
        }

        var maxSafeTrim = Math.Max(0, _activeConversation.Messages.Count - _loadedMessageStartIndex - ChatMessageWindowHelper.DefaultTrimTargetSize);
        trimCount = Math.Min(trimCount, maxSafeTrim);
        if (trimCount <= 0)
        {
            return 0;
        }

        var actualTrimmed = ChatMessageWindowHelper.RemoveLeadingAndDispose(Messages, trimCount);

        _loadedMessageStartIndex += actualTrimmed;
        NotifyMessageWindowChanged();
        return actualTrimmed;
    }

    [RelayCommand]
    private void OpenConversation(ConversationListItemViewModel item)
    {
        IsSearchOpen = false;
        if (item.Record.Id == _activeConversation.Id)
        {
            ActiveView = "Chat";
            return;
        }
        if (_activeConversation.Messages.Count > 0 &&
            _conversations.Any(c => c.Id == _activeConversation.Id))
        {
            _navBackStack.Add(_activeConversation.Id);
        }
        _navForwardStack.Clear();
        LoadConversationIntoView(item.Record);
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    [RelayCommand]
    private void NavigateBack()
    {
        ConversationRecord? prev = null;
        while (_navBackStack.Count > 0)
        {
            var prevId = _navBackStack[^1];
            _navBackStack.RemoveAt(_navBackStack.Count - 1);
            if (prevId == _activeConversation.Id) continue;
            prev = _conversations.FirstOrDefault(c => c.Id == prevId);
            if (prev is not null) break;
        }

        if (prev is not null)
        {
            if (_activeConversation.Messages.Count > 0 &&
                _conversations.Any(c => c.Id == _activeConversation.Id))
            {
                _navForwardStack.Add(_activeConversation.Id);
            }
            LoadConversationIntoView(prev);
        }

        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    [RelayCommand]
    private void NavigateForward()
    {
        ConversationRecord? next = null;
        while (_navForwardStack.Count > 0)
        {
            var nextId = _navForwardStack[^1];
            _navForwardStack.RemoveAt(_navForwardStack.Count - 1);
            if (nextId == _activeConversation.Id) continue;
            next = _conversations.FirstOrDefault(c => c.Id == nextId);
            if (next is not null) break;
        }

        if (next is not null)
        {
            if (_activeConversation.Messages.Count > 0 &&
                _conversations.Any(c => c.Id == _activeConversation.Id))
            {
                _navBackStack.Add(_activeConversation.Id);
            }
            LoadConversationIntoView(next);
        }

        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    private void LoadConversationIntoView(ConversationRecord record)
    {
        DetachActiveGenerationForConversationSwitch();
        IsRewindModalOpen = false;
        _sessionApprovedTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _isLoadingConversation = true;
        try
        {
            _activeConversation = record;
            // Jangan hapus record.ProjectId bila proyek asalnya sudah dihapus dari _projects
            SelectedProject = record.ProjectId is null ? null : _projects.FirstOrDefault(p => p.Id == record.ProjectId);
            SelectedHostMode = record.HostMode;
            SelectedSshHost = record.SshHostId is null ? null : _sshHosts.FirstOrDefault(h => h.Id == record.SshHostId);
            SelectedWorkspaceMode = record.WorkspaceMode;
            SelectedPermissionMode = record.PermissionMode;

            var resolvedPair = ConversationProviderResolver.ResolveForConversation(
                record.ProviderId,
                record.ModelId,
                _providers,
                AvailableModels,
                _settings.DefaultProviderId,
                _settings.DefaultModelId,
                IsProviderConfigured);
            SelectedProvider = resolvedPair.Provider;
            SelectedModel = resolvedPair.Model;

            SelectedThinkingEffort = SelectedModel is not null
                ? ModelEffortDetector.ResolveEffort(SelectedModel, record.ThinkingEffort)
                : record.ThinkingEffort;

            RefreshModelGroupSelectionState();
            OnPropertyChanged(nameof(ActiveModelLabel));
        }
        finally
        {
            _isLoadingConversation = false;
        }

        PopulateWindowedMessages(record);
        SelectedDiffFile = SessionDiffFiles.LastOrDefault();
        OnPropertyChanged(nameof(HasSessionDiffs));

        ActiveView = "Chat";
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(GreetingText));
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));
        UpdateContextRing();
        RebuildSidebarCollections();
        if (IsRightPanelVisible && IsGitTab)
        {
            FireAndForget(RefreshGitWorkbenchAsync(), nameof(RefreshGitWorkbenchAsync));
        }
        ScrollToBottomRequested?.Invoke(true);
    }

    [RelayCommand]
    private void DeleteConversation(ConversationListItemViewModel item)
    {
        AskConfirm("Delete Conversation", $"Delete \"{item.Title}\" permanently from portable storage?", () =>
        {
            _deletedConversationIds.Add(item.Id);
            if (string.Equals(_generatingConversationId, item.Id, StringComparison.Ordinal))
            {
                DetachActiveGenerationForConversationSwitch();
            }
            _store.DeleteConversation(item.Id);
            _conversations.RemoveAll(c => c.Id == item.Id);
            if (_activeConversation.Id == item.Id)
            {
                NewConversation();
            }
            else
            {
                RebuildSidebarCollections();
            }
            PruneNavigationStacks();
            ShowToast("Conversation deleted.", "info");
        });
    }

}
