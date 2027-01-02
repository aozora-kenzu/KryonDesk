using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Git;
using KryonDesk.Core.Models;

namespace KryonDesk.App.ViewModels;

// Kartu satu worker pada tampilan Multi-Agent Swarm
public sealed partial class SwarmWorkerCardViewModel : ObservableObject
{
    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];

    [ObservableProperty] private string _roleName = string.Empty;
    [ObservableProperty] private string _prompt = string.Empty;
    [ObservableProperty] private SwarmWorkerStatus _status = SwarmWorkerStatus.Queued;
    [ObservableProperty] private string _activityText = "Idle";
    [ObservableProperty] private string _branchName = string.Empty;
    [ObservableProperty] private string _worktreePath = string.Empty;
    [ObservableProperty] private bool _usedIsolatedWorktree;
    public string SourceWorkspaceRoot { get; set; } = string.Empty;
    [ObservableProperty] private int _stepCount;
    [ObservableProperty] private int _diffCount;
    [ObservableProperty] private string _durationText = string.Empty;
    [ObservableProperty] private string _responseText = string.Empty;
    [ObservableProperty] private SwarmWorkerResult? _result;

    public string StatusText => Status switch
    {
        SwarmWorkerStatus.CreatingWorktree => "Worktree...",
        SwarmWorkerStatus.Running => "Running",
        SwarmWorkerStatus.Completed => "Completed",
        SwarmWorkerStatus.Failed => "Failed",
        SwarmWorkerStatus.Cancelled => "Cancelled",
        _ => "Ready"
    };

    public string StatusBadgeBackground => Status switch
    {
        SwarmWorkerStatus.CreatingWorktree or SwarmWorkerStatus.Running => "#19263d",
        SwarmWorkerStatus.Completed => "#132c22",
        SwarmWorkerStatus.Failed => "#3b171b",
        SwarmWorkerStatus.Cancelled => "#352912",
        _ => "#1f1f28"
    };

    public string StatusBadgeForeground => Status switch
    {
        SwarmWorkerStatus.CreatingWorktree or SwarmWorkerStatus.Running => "#60a5fa",
        SwarmWorkerStatus.Completed => "#34d399",
        SwarmWorkerStatus.Failed => "#f87171",
        SwarmWorkerStatus.Cancelled => "#fbbf24",
        _ => "#9a9aa6"
    };

    public bool HasBranch => !string.IsNullOrWhiteSpace(BranchName);
    public bool HasDuration => !string.IsNullOrWhiteSpace(DurationText);
    public bool HasResponse => !string.IsNullOrWhiteSpace(ResponseText);
    public bool HasDiffs => Result is { FileDiffs.Count: > 0 } || DiffCount > 0;
    public bool CanApplyChanges => Status == SwarmWorkerStatus.Completed && Result is { FileDiffs.Count: > 0 };
    public string StatsText => $"{StepCount} steps · {DiffCount} files";

    partial void OnStatusChanged(SwarmWorkerStatus value)
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusBadgeBackground));
        OnPropertyChanged(nameof(StatusBadgeForeground));
        OnPropertyChanged(nameof(CanApplyChanges));
    }

    partial void OnBranchNameChanged(string value) => OnPropertyChanged(nameof(HasBranch));
    partial void OnDurationTextChanged(string value) => OnPropertyChanged(nameof(HasDuration));
    partial void OnResponseTextChanged(string value) => OnPropertyChanged(nameof(HasResponse));
    partial void OnStepCountChanged(int value) => OnPropertyChanged(nameof(StatsText));
    partial void OnDiffCountChanged(int value)
    {
        OnPropertyChanged(nameof(StatsText));
        OnPropertyChanged(nameof(HasDiffs));
    }
    partial void OnResultChanged(SwarmWorkerResult? value)
    {
        OnPropertyChanged(nameof(HasDiffs));
        OnPropertyChanged(nameof(CanApplyChanges));
    }
}

public sealed partial class MainWindowViewModel
{
    public ObservableCollection<SwarmWorkerCardViewModel> SwarmWorkers { get; } = [];

    [ObservableProperty] private bool _swarmUseIsolatedWorktrees = true;
    [ObservableProperty] private bool _isSwarmRunning;
    [ObservableProperty] private string _swarmStatusSummary = "Configure 2+ parallel workers and launch them across isolated Git worktrees.";

    private CancellationTokenSource? _swarmCts;
    private ParallelSwarmService? _swarmService;
    private int _swarmRunVersion;

    public int ActiveSwarmWorkersCount =>
        SwarmWorkers.Count(w => w.Status is SwarmWorkerStatus.Running or SwarmWorkerStatus.CreatingWorktree);

    public bool HasSwarmWorktrees =>
        SwarmWorkers.Any(w => w.UsedIsolatedWorktree && !string.IsNullOrWhiteSpace(w.WorktreePath));

    private void InitializeSwarmDefaults()
    {
        if (SwarmWorkers.Count > 0) return;
        SwarmWorkers.Add(new SwarmWorkerCardViewModel
        {
            RoleName = "Implementation",
            Prompt = string.Empty
        });
        SwarmWorkers.Add(new SwarmWorkerCardViewModel
        {
            RoleName = "Tests & Review",
            Prompt = string.Empty
        });
    }

    private ParallelSwarmService GetSwarmService()
        => _swarmService ??= new ParallelSwarmService(_orchestrator, _git, _log);

    [RelayCommand]
    private void AddSwarmWorker()
    {
        if (SwarmWorkers.Count >= ParallelSwarmService.MaxWorkers)
        {
            ShowToast($"Maximum {ParallelSwarmService.MaxWorkers} parallel swarm workers reached.", "warn");
            return;
        }
        SwarmWorkers.Add(new SwarmWorkerCardViewModel
        {
            RoleName = $"Worker {SwarmWorkers.Count + 1}",
            Prompt = string.Empty
        });
    }

    [RelayCommand]
    private void RemoveSwarmWorker(SwarmWorkerCardViewModel? card)
    {
        if (card is null || IsSwarmRunning) return;
        if (SwarmWorkers.Count <= 1)
        {
            ShowToast("At least one swarm worker is required.", "warn");
            return;
        }
        SwarmWorkers.Remove(card);
        OnPropertyChanged(nameof(HasSwarmWorktrees));
        OnPropertyChanged(nameof(ActiveSwarmWorkersCount));
    }

    [RelayCommand]
    private async Task RunSwarmAsync()
    {
        if (IsSwarmRunning) return;

        if (SelectedProvider is null || SelectedModel is null ||
            !KryonDesk.Core.Providers.ConversationProviderResolver.IsValidActivePair(SelectedProvider, SelectedModel, _providers))
        {
            RefreshAvailableModels();
            ShowToast("Select an enabled provider and matching model before launching Swarm.", "warn");
            return;
        }

        var workspaceRoot = ResolveActiveWorkspaceDir();
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            ShowToast("Select a local project folder before launching Swarm.", "warn");
            return;
        }

        var activeCards = SwarmWorkers.Where(w => !string.IsNullOrWhiteSpace(w.Prompt)).ToList();
        if (activeCards.Count == 0)
        {
            ShowToast("Enter a task prompt for at least one worker.", "warn");
            return;
        }

        var useIsolation = SwarmUseIsolatedWorktrees && GitService.IsGitRepository(workspaceRoot);
        if (SwarmUseIsolatedWorktrees && !useIsolation)
        {
            ShowToast("Selected project is not a Git repository — running workers without worktree isolation.", "warn");
        }

        // Bersihkan worktree lama dari worker yang akan dijalankan ulang agar tidak bocor di disk
        var staleByRoot = activeCards
            .Where(c => c.Result is { UsedIsolatedWorktree: true } && !string.IsNullOrWhiteSpace(c.WorktreePath))
            .GroupBy(c => string.IsNullOrWhiteSpace(c.SourceWorkspaceRoot) ? workspaceRoot : c.SourceWorkspaceRoot, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var grp in staleByRoot)
        {
            if (Directory.Exists(grp.Key))
            {
                try
                {
                    await GetSwarmService().CleanupWorktreesAsync(grp.Key, grp.Select(c => c.Result!).ToList());
                }
                catch { }
            }
        }

        foreach (var card in activeCards)
        {
            card.Status = SwarmWorkerStatus.Queued;
            card.ActivityText = "Queued...";
            card.ResponseText = string.Empty;
            card.DurationText = string.Empty;
            card.StepCount = 0;
            card.DiffCount = 0;
            card.BranchName = string.Empty;
            card.WorktreePath = string.Empty;
            card.UsedIsolatedWorktree = false;
            card.SourceWorkspaceRoot = workspaceRoot;
            card.Result = null;
        }

        var runVersion = Interlocked.Increment(ref _swarmRunVersion);
        _swarmCts?.Dispose();
        _swarmCts = new CancellationTokenSource();
        IsSwarmRunning = true;
        SwarmStatusSummary = $"Running {activeCards.Count} worker(s) in parallel{(useIsolation ? " (isolated Git worktrees)" : "")}...";
        OnPropertyChanged(nameof(ActiveSwarmWorkersCount));
        OnPropertyChanged(nameof(HasSwarmWorktrees));

        var request = new SwarmRunRequest
        {
            WorkspaceRoot = workspaceRoot,
            DataDirectory = _store.Paths.DataDirectory,
            ProjectId = SelectedProject?.Id,
            ProjectName = SelectedProject?.Name,
            Provider = SelectedProvider,
            ModelId = SelectedModel.Id,
            ModelDescriptor = SelectedModel,
            ThinkingEffort = SelectedThinkingEffort,
            PermissionMode = SelectedPermissionMode,
            UseIsolatedWorktrees = useIsolation,
            MaxStepsPerWorker = Math.Clamp(MaxAgentSteps, 1, 20),
            EnabledPlugins = [.. _plugins.Where(p => p.Enabled)],
            EnabledConnectors = GetActiveConnectorsSnapshot(),
            SystemPromptOverride = SystemPromptOverride,
            ProjectContextPrompt = ProjectContextService.BuildCombinedContextPrompt(
                workspaceRoot,
                _store.Paths.MemoryDirectory,
                SelectedProject?.Id,
                SelectedProject?.Name),
            Tasks = activeCards.Select(c => new SwarmTaskSpec
            {
                Id = c.Id,
                RoleName = c.RoleName,
                Prompt = c.Prompt
            }).ToList(),
            OnWorkerProgress = progress => Dispatcher.UIThread.Post(() =>
            {
                if (Volatile.Read(ref _swarmRunVersion) != runVersion) return;
                var card = SwarmWorkers.FirstOrDefault(w => w.Id == progress.TaskId);
                if (card is null) return;
                // Jangan timpa state terminal (Completed/Failed/Cancelled) dengan event progress yang terlambat
                if (card.Result is not null &&
                    card.Status is SwarmWorkerStatus.Completed or SwarmWorkerStatus.Failed or SwarmWorkerStatus.Cancelled)
                {
                    return;
                }
                card.Status = progress.Status;
                card.ActivityText = progress.ActivityText;
                if (!string.IsNullOrWhiteSpace(progress.BranchName)) card.BranchName = progress.BranchName;
                if (!string.IsNullOrWhiteSpace(progress.WorktreePath))
                {
                    card.WorktreePath = progress.WorktreePath;
                    card.UsedIsolatedWorktree = useIsolation;
                }
                if (progress.StepCount > 0) card.StepCount = progress.StepCount;
                if (progress.DiffCount > 0) card.DiffCount = progress.DiffCount;
                OnPropertyChanged(nameof(ActiveSwarmWorkersCount));
                OnPropertyChanged(nameof(HasSwarmWorktrees));
            })
        };

        try
        {
            var results = await GetSwarmService().RunParallelAsync(request, _swarmCts.Token);
            foreach (var res in results)
            {
                var card = SwarmWorkers.FirstOrDefault(w => w.Id == res.TaskId);
                if (card is null) continue;
                card.Result = res;
                card.Status = res.Status;
                card.BranchName = res.BranchName;
                card.WorktreePath = res.WorktreePath;
                card.UsedIsolatedWorktree = res.UsedIsolatedWorktree;
                card.SourceWorkspaceRoot = workspaceRoot;
                card.StepCount = res.Steps.Count;
                card.DiffCount = res.FileDiffs.Count;
                card.DurationText = $"{res.DurationSeconds:0.0}s";
                card.ResponseText = res.Status == SwarmWorkerStatus.Failed && string.IsNullOrWhiteSpace(res.ResponseText)
                    ? res.ErrorMessage
                    : res.ResponseText;
            }

            var okCount = results.Count(r => r.Status == SwarmWorkerStatus.Completed);
            var failCount = results.Count(r => r.Status == SwarmWorkerStatus.Failed);
            SwarmStatusSummary = $"Finished: {okCount}/{results.Count} succeeded" + (failCount > 0 ? $", {failCount} failed." : ".");
            RefreshUsageSummary();
            ShowToast(SwarmStatusSummary, failCount > 0 ? "warn" : "success");
            DesktopNotificationRequested?.Invoke(
                "KryonDesk — Swarm Completed",
                SwarmStatusSummary,
                DesktopNotificationKind.AgentCompleted,
                false);
        }
        catch (OperationCanceledException)
        {
            foreach (var card in activeCards)
            {
                if (card.Status is SwarmWorkerStatus.Queued or SwarmWorkerStatus.CreatingWorktree or SwarmWorkerStatus.Running)
                {
                    card.Status = SwarmWorkerStatus.Cancelled;
                    card.ActivityText = "Cancelled";
                }
            }
            SwarmStatusSummary = "Swarm run cancelled.";
            ShowToast("Swarm run cancelled.", "info");
        }
        catch (Exception ex)
        {
            SwarmStatusSummary = $"Swarm error: {ex.Message}";
            _log.Error("Swarm", "Swarm execution failed", ex);
            ShowToast($"Swarm failed: {ex.Message}", "error");
        }
        finally
        {
            IsSwarmRunning = false;
            OnPropertyChanged(nameof(ActiveSwarmWorkersCount));
            OnPropertyChanged(nameof(HasSwarmWorktrees));
        }
    }

    [RelayCommand]
    private void StopSwarm()
    {
        try
        {
            _swarmCts?.Cancel();
        }
        catch (ObjectDisposedException) { }
    }

    [RelayCommand]
    private void InspectSwarmWorkerDiffs(SwarmWorkerCardViewModel? card)
    {
        if (card?.Result is not { FileDiffs.Count: > 0 } res)
        {
            ShowToast("No recorded file diffs for this worker.", "info");
            return;
        }

        SessionDiffFiles.Clear();
        foreach (var diff in res.FileDiffs)
        {
            SessionDiffFiles.Add(diff);
        }
        SelectedDiffFile = SessionDiffFiles.FirstOrDefault();
        OnPropertyChanged(nameof(HasSessionDiffs));
        RightPanelTab = "Diff";
        IsRightPanelVisible = true;
    }

    [RelayCommand]
    private void ApplySwarmWorkerChanges(SwarmWorkerCardViewModel? card)
    {
        if (card?.Result is not { FileDiffs.Count: > 0 } res) return;
        // Gunakan workspace asal saat Swarm dijalankan agar pergantian project tidak menimpa project lain
        var workspaceRoot = !string.IsNullOrWhiteSpace(card.SourceWorkspaceRoot) && Directory.Exists(card.SourceWorkspaceRoot)
            ? card.SourceWorkspaceRoot
            : ResolveActiveWorkspaceDir();
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            ShowToast("Main workspace directory is not available.", "warn");
            return;
        }

        AskConfirm(
            "Apply Swarm Changes",
            $"Apply {res.FileDiffs.Count} changed file(s) from worker '{res.RoleName}' into '{Path.GetFileName(workspaceRoot)}'?",
            () =>
            {
                var (applied, errors) = ParallelSwarmService.ApplyWorkerChangesToWorkspace(workspaceRoot, res);
                if (errors.Count > 0)
                {
                    _log.Warn("Swarm", $"Apply errors for '{res.RoleName}': {string.Join("; ", errors)}");
                    ShowToast($"Applied {applied} file(s), {errors.Count} skipped/failed.", "warn");
                }
                else
                {
                    ShowToast($"Applied {applied} file(s) from '{res.RoleName}'.", "success");
                }
                FireAndForget(RefreshGitWorkbenchAsync(), nameof(RefreshGitWorkbenchAsync));
            });
    }

    [RelayCommand]
    private async Task CleanupSwarmWorktreesAsync()
    {
        if (IsSwarmRunning)
        {
            ShowToast("Stop running swarm workers before cleaning up worktrees.", "warn");
            return;
        }

        var cardsWithWorktree = SwarmWorkers
            .Where(w => w.UsedIsolatedWorktree && !string.IsNullOrWhiteSpace(w.WorktreePath))
            .ToList();

        if (cardsWithWorktree.Count == 0)
        {
            ShowToast("No temporary swarm worktrees to clean up.", "info");
            return;
        }

        var totalRemoved = 0;
        var allErrors = new List<string>();
        foreach (var card in cardsWithWorktree)
        {
            var root = !string.IsNullOrWhiteSpace(card.SourceWorkspaceRoot) && Directory.Exists(card.SourceWorkspaceRoot)
                ? card.SourceWorkspaceRoot
                : ResolveActiveWorkspaceDir();
            if (string.IsNullOrWhiteSpace(root))
            {
                allErrors.Add($"{card.RoleName}: workspace root unavailable");
                continue;
            }

            var targetResult = card.Result ?? new SwarmWorkerResult
            {
                TaskId = card.Id,
                RoleName = card.RoleName,
                UsedIsolatedWorktree = true,
                WorktreePath = card.WorktreePath,
                BranchName = card.BranchName
            };

            var (removed, errors) = await GetSwarmService().CleanupWorktreesAsync(root, [targetResult]);
            totalRemoved += removed;
            if (errors.Count == 0)
            {
                card.UsedIsolatedWorktree = false;
                card.WorktreePath = string.Empty;
                if (card.Result is not null)
                {
                    card.Result.UsedIsolatedWorktree = false;
                    card.Result.WorktreePath = string.Empty;
                }
            }
            else
            {
                allErrors.AddRange(errors);
            }
        }

        OnPropertyChanged(nameof(HasSwarmWorktrees));
        if (allErrors.Count > 0)
        {
            ShowToast($"Removed {totalRemoved} worktree(s), {allErrors.Count} failed.", "warn");
        }
        else
        {
            ShowToast($"Cleaned up {totalRemoved} temporary swarm worktree(s).", "success");
        }
    }
}
