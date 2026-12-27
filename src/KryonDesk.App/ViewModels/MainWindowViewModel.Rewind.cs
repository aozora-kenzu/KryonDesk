using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Models;

namespace KryonDesk.App.ViewModels;

// Partial class khusus fitur /rewind & /undo percakapan untuk seluruh provider di KryonDesk
public sealed partial class MainWindowViewModel
{
    [ObservableProperty] private bool _isRewindModalOpen;
    [ObservableProperty] private bool _rewindRestoreFiles = true;
    [ObservableProperty] private RewindCheckpointViewModel? _selectedRewindCheckpoint;
    public ObservableCollection<RewindCheckpointViewModel> RewindCheckpoints { get; } = [];

    public bool CanRevertRewindWorkspaceFiles => _activeConversation.HostMode == HostMode.Local;
    public bool SelectedRewindHasRevertibleFiles => CanRevertRewindWorkspaceFiles && SelectedRewindCheckpoint is { RevertibleFileCount: > 0 };
    public bool CanConfirmRewind => SelectedRewindCheckpoint is not null && !IsGenerating;
    public string RewindRestoreFilesLabel
    {
        get
        {
            if (SelectedRewindCheckpoint is not { RevertibleFileCount: > 0 } cp)
            {
                return "No local workspace file changes recorded after this turn";
            }

            if (!CanRevertRewindWorkspaceFiles)
            {
                return $"Workspace file rollback is Local-only (SSH chat history will still rewind)";
            }

            return $"Also revert/remove {cp.RevertibleFileCount} changed {(cp.RevertibleFileCount == 1 ? "file" : "files")} in workspace";
        }
    }

    private string? ResolveActiveConversationWorkspaceRoot()
    {
        if (!string.IsNullOrWhiteSpace(_activeConversation.WorktreePath) && Directory.Exists(_activeConversation.WorktreePath))
        {
            return _activeConversation.WorktreePath;
        }
        if (!string.IsNullOrWhiteSpace(SelectedProject?.LocalPath) && Directory.Exists(SelectedProject.LocalPath))
        {
            return SelectedProject.LocalPath;
        }
        if (!string.IsNullOrWhiteSpace(_activeConversation.ProjectId))
        {
            var matchedProject = _projects.FirstOrDefault(p => p.Id == _activeConversation.ProjectId);
            if (!string.IsNullOrWhiteSpace(matchedProject?.LocalPath) && Directory.Exists(matchedProject.LocalPath))
            {
                return matchedProject.LocalPath;
            }
        }
        return null;
    }

    partial void OnSelectedRewindCheckpointChanged(RewindCheckpointViewModel? value)
    {
        foreach (var cp in RewindCheckpoints)
        {
            cp.IsSelected = ReferenceEquals(cp, value);
        }
        OnPropertyChanged(nameof(SelectedRewindHasRevertibleFiles));
        OnPropertyChanged(nameof(CanConfirmRewind));
        OnPropertyChanged(nameof(RewindRestoreFilesLabel));
    }

    [RelayCommand]
    private void OpenRewindModal(ChatMessageViewModel? targetMessage = null)
        => OpenRewindModalCore(targetMessage, stepsBackFromLatest: 1);

    private void OpenRewindModalCore(ChatMessageViewModel? targetMessage, int stepsBackFromLatest)
    {
        if (IsGenerating)
        {
            ShowToast("Stop the current response before rewinding.", "warn");
            return;
        }

        var checkpoints = ConversationRewindHelper.BuildCheckpoints(_activeConversation);
        if (checkpoints.Count == 0)
        {
            ShowToast("No earlier turns to rewind in this conversation.", "info");
            return;
        }

        RewindCheckpoints.Clear();
        foreach (var cp in checkpoints)
        {
            RewindCheckpoints.Add(new RewindCheckpointViewModel(cp));
        }

        RewindCheckpointViewModel? preselected = null;
        if (targetMessage is not null)
        {
            var userIdx = ConversationRewindHelper.FindPrecedingUserMessageIndex(_activeConversation, targetMessage.Model.Id);
            if (userIdx >= 0)
            {
                preselected = RewindCheckpoints.FirstOrDefault(c => c.MessageIndex == userIdx);
            }
        }

        if (preselected is null)
        {
            var idx = Math.Clamp(stepsBackFromLatest - 1, 0, RewindCheckpoints.Count - 1);
            preselected = RewindCheckpoints[idx];
        }

        OnPropertyChanged(nameof(CanRevertRewindWorkspaceFiles));
        SelectedRewindCheckpoint = preselected;
        RewindRestoreFiles = CanRevertRewindWorkspaceFiles && preselected.RevertibleFileCount > 0;
        IsRewindModalOpen = true;
        OnPropertyChanged(nameof(SelectedRewindHasRevertibleFiles));
        OnPropertyChanged(nameof(RewindRestoreFilesLabel));
        OnPropertyChanged(nameof(CanConfirmRewind));
    }

    [RelayCommand]
    private void SelectRewindCheckpoint(RewindCheckpointViewModel? item)
    {
        if (item is null) return;
        SelectedRewindCheckpoint = item;
        // Selalu sinkronkan ulang checkbox saat pindah checkpoint agar memilih turn lebih awal dengan perubahan file kembali mengaktifkan rollback
        RewindRestoreFiles = CanRevertRewindWorkspaceFiles && item.RevertibleFileCount > 0;
    }

    [RelayCommand]
    private void CancelRewind()
    {
        IsRewindModalOpen = false;
    }

    [RelayCommand]
    private void ConfirmRewind()
    {
        if (SelectedRewindCheckpoint is not { } selected)
        {
            IsRewindModalOpen = false;
            return;
        }

        if (IsGenerating)
        {
            ShowToast("Stop the current response before rewinding.", "warn");
            return;
        }

        var previousDraft = PromptText;
        var shouldRestoreFiles = CanRevertRewindWorkspaceFiles && RewindRestoreFiles && selected.RevertibleFileCount > 0;
        var workspaceRoot = ResolveActiveConversationWorkspaceRoot();

        var result = ConversationRewindHelper.Rewind(
            _activeConversation,
            selected.MessageIndex,
            revertWorkspaceFiles: shouldRestoreFiles,
            workspaceRoot: workspaceRoot);

        if (!result.Success)
        {
            // Pulihkan draf prompt jika rewind gagal
            PromptText = previousDraft;
            ShowToast($"Rewind failed: {result.Error}", "error");
            return;
        }

        IsRewindModalOpen = false;

        if (result.RestoredFilesCount > 0 || result.DeletedFilesCount > 0)
        {
            SyncWorkspaceViewsAfterFileRollback(result.RestoredFilePaths, result.DeletedFilePaths);
        }

        // Sinkronkan ulang koleksi UI pesan (dengan sliding window) & diff sesi
        PopulateWindowedMessages(_activeConversation);
        SelectedDiffFile = SessionDiffFiles.LastOrDefault();
        OnPropertyChanged(nameof(HasSessionDiffs));

        // Pulihkan teks & lampiran prompt dari turn yang di-rewind ke composer agar siap diedit & dikirim ulang
        ChatMessageWindowHelper.ClearAndDispose(Attachments);
        foreach (var att in result.RestoredAttachments)
        {
            Attachments.Add(new AttachmentViewModel(att, _store.Paths.DataDirectory));
        }
        OnPropertyChanged(nameof(HasAttachments));
        PromptText = result.RestoredPrompt;

        if (_conversations.Any(c => c.Id == _activeConversation.Id))
        {
            _store.SaveConversation(_activeConversation);
        }

        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(GreetingText));
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));
        UpdateContextRing();
        RebuildSidebarCollections();
        ScrollToBottomRequested?.Invoke(true);

        var summaryParts = new List<string>
        {
            $"Rewound {result.RemovedMessageCount} {(result.RemovedMessageCount == 1 ? "message" : "messages")}"
        };
        if (result.RestoredFilesCount > 0)
        {
            summaryParts.Add($"restored {result.RestoredFilesCount} {(result.RestoredFilesCount == 1 ? "file" : "files")}");
        }
        if (result.DeletedFilesCount > 0)
        {
            summaryParts.Add($"removed {result.DeletedFilesCount} new {(result.DeletedFilesCount == 1 ? "file" : "files")}");
        }
        if (result.SkippedBinaryCount > 0)
        {
            summaryParts.Add($"{result.SkippedBinaryCount} binary skipped");
        }
        if (result.FailedFiles.Count > 0)
        {
            summaryParts.Add($"{result.FailedFiles.Count} file rollback error(s)");
            _log.Warn("Rewind", $"Some files could not be restored: {string.Join("; ", result.FailedFiles)}");
        }

        ShowToast(string.Join(" · ", summaryParts) + ".", result.FailedFiles.Count > 0 ? "warn" : "success");
    }
}
