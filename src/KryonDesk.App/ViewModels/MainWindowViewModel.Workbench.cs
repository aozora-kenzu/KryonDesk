using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Git;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;

namespace KryonDesk.App.ViewModels;

public sealed record TerminalLineItem(string Text, bool IsError, bool IsCommand = false)
{
    private static readonly IBrush CommandBrush = new ImmutableSolidColorBrush(Color.Parse("#60a5fa"));
    private static readonly IBrush ErrorBrush = new ImmutableSolidColorBrush(Color.Parse("#f87171"));
    private static readonly IBrush NormalBrush = new ImmutableSolidColorBrush(Color.Parse("#d4d4d8"));

    public IBrush ForegroundBrush => IsCommand ? CommandBrush : (IsError ? ErrorBrush : NormalBrush);
}

public sealed partial class MainWindowViewModel
{
    private readonly InteractiveTerminalService _terminal;
    private int _gitWorkbenchVersion;
    private int _terminalGeneration;
    private string _lastTerminalCommand = string.Empty;
    private int _lastTerminalExitCode;
    private string _lastTerminalOutput = string.Empty;

    // ==================== Built-in Terminal State ====================
    [ObservableProperty] private string _terminalCommandInput = string.Empty;
    [ObservableProperty] private bool _isTerminalRunning;
    [ObservableProperty] private string _terminalStatusText = "Ready (PowerShell)";

    public ObservableCollection<TerminalLineItem> TerminalLines { get; } = [];
    public bool HasTerminalOutput => TerminalLines.Count > 0;
    public bool HasLastTerminalRun => !string.IsNullOrWhiteSpace(_lastTerminalCommand);

    // ==================== Interactive Git Workbench State ====================
    [ObservableProperty] private bool _isGitWorkbenchBusy;
    [ObservableProperty] private string _gitCommitMessage = string.Empty;
    [ObservableProperty] private string _gitWorkbenchStatusText = string.Empty;
    [ObservableProperty] private bool _isGeneratingCommitMessage;

    public ObservableCollection<GitFileChange> GitStagedFiles { get; } = [];
    public ObservableCollection<GitFileChange> GitUnstagedFiles { get; } = [];
    public ObservableCollection<GitCommitSummary> GitRecentCommits { get; } = [];
    public ObservableCollection<GitStashEntry> GitStashes { get; } = [];

    public int GitStagedCount => GitStagedFiles.Count;
    public int GitUnstagedCount => GitUnstagedFiles.Count;
    public bool HasGitStagedFiles => GitStagedFiles.Count > 0;
    public bool HasGitUnstagedFiles => GitUnstagedFiles.Count > 0;
    public bool HasGitCommits => GitRecentCommits.Count > 0;
    public bool HasGitStashes => GitStashes.Count > 0;

    // Right panel tab computed properties for Git & Terminal
    public bool IsGitTab => RightPanelTab == "Git";
    public bool IsTerminalTab => RightPanelTab == "Terminal";
    public IBrush GitTabForeground => IsGitTab ? SolidColorBrush.Parse("#f3f4f6") : SolidColorBrush.Parse("#9a9aa6");
    public IBrush TerminalTabForeground => IsTerminalTab ? SolidColorBrush.Parse("#f3f4f6") : SolidColorBrush.Parse("#9a9aa6");
    public IBrush GitTabBackground => IsGitTab ? SolidColorBrush.Parse("#1c1c24") : Brushes.Transparent;
    public IBrush TerminalTabBackground => IsTerminalTab ? SolidColorBrush.Parse("#1c1c24") : Brushes.Transparent;

    private string ResolveActiveWorkspaceDir()
    {
        if (!string.IsNullOrWhiteSpace(_activeConversation.WorktreePath) && Directory.Exists(_activeConversation.WorktreePath))
        {
            return _activeConversation.WorktreePath;
        }
        if (SelectedProject is not null && Directory.Exists(SelectedProject.LocalPath))
        {
            return SelectedProject.LocalPath;
        }
        return _store.Paths.AppDirectory;
    }

    // ==================== Terminal Commands ====================

    [RelayCommand]
    private async Task RunTerminalCommandAsync()
    {
        var cmd = (TerminalCommandInput ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cmd) || IsTerminalRunning) return;

        var cwd = ResolveActiveWorkspaceDir();
        var gen = Volatile.Read(ref _terminalGeneration);
        TerminalCommandInput = string.Empty;
        IsTerminalRunning = true;
        TerminalStatusText = $"Running in {Path.GetFileName(cwd)}...";
        _lastTerminalCommand = cmd;
        _lastTerminalExitCode = 0;
        _lastTerminalOutput = string.Empty;
        OnPropertyChanged(nameof(HasLastTerminalRun));

        AppendTerminalLine($"> {cmd}", isError: false, isCommand: true);

        try
        {
            var result = await _terminal.RunCommandAsync(
                cmd,
                cwd,
                (line, isErr) => Dispatcher.UIThread.Post(() =>
                {
                    if (Volatile.Read(ref _terminalGeneration) != gen) return;
                    AppendTerminalLine(line, isErr);
                }));

            _lastTerminalExitCode = result.ExitCode;
            _lastTerminalOutput = result.CombinedOutput;

            var status = result.WasCancelled
                ? $"Stopped ({result.Duration.TotalSeconds:0.0}s)"
                : $"Exit {result.ExitCode} ({result.Duration.TotalSeconds:0.0}s)";

            // Antrekan baris exit lewat UIThread.Post agar selalu tampil SETELAH seluruh baris stdout/stderr sebelumnya
            Dispatcher.UIThread.Post(() =>
            {
                TerminalStatusText = status;
                if (Volatile.Read(ref _terminalGeneration) == gen)
                {
                    AppendTerminalLine($"[{status}]", isError: result.ExitCode != 0 && !result.WasCancelled);
                }
            });
        }
        catch (OperationCanceledException)
        {
            Dispatcher.UIThread.Post(() =>
            {
                TerminalStatusText = "Stopped";
                if (Volatile.Read(ref _terminalGeneration) == gen)
                {
                    AppendTerminalLine("[Stopped]", isError: false);
                }
            });
        }
        catch (Exception ex)
        {
            _log.Error("Terminal", $"Failed to execute terminal command '{cmd}'", ex);
            Dispatcher.UIThread.Post(() =>
            {
                TerminalStatusText = $"Error: {ex.Message}";
                if (Volatile.Read(ref _terminalGeneration) == gen)
                {
                    AppendTerminalLine($"[Error: {ex.Message}]", isError: true);
                }
                ShowToast($"Terminal error: {ex.Message}", "error");
            });
        }
        finally
        {
            IsTerminalRunning = false;
            OnPropertyChanged(nameof(HasLastTerminalRun));
        }
    }

    [RelayCommand]
    private void StopTerminalCommand()
    {
        if (!IsTerminalRunning) return;
        _terminal.CancelRunning();
        TerminalStatusText = "Stopping process...";
    }

    [RelayCommand]
    private void ClearTerminal()
    {
        Interlocked.Increment(ref _terminalGeneration);
        TerminalLines.Clear();
        _lastTerminalCommand = string.Empty;
        _lastTerminalOutput = string.Empty;
        if (!IsTerminalRunning)
        {
            TerminalStatusText = "Ready (PowerShell)";
        }
        OnPropertyChanged(nameof(HasTerminalOutput));
        OnPropertyChanged(nameof(HasLastTerminalRun));
    }

    [RelayCommand]
    private void SendTerminalOutputToChat()
    {
        if (string.IsNullOrWhiteSpace(_lastTerminalCommand) && TerminalLines.Count == 0)
        {
            ShowToast("No terminal output to send.", "info");
            return;
        }

        var cmd = string.IsNullOrWhiteSpace(_lastTerminalCommand) ? "terminal" : _lastTerminalCommand;
        var output = !string.IsNullOrWhiteSpace(_lastTerminalOutput)
            ? _lastTerminalOutput
            : string.Join(Environment.NewLine, TerminalLines.TakeLast(60).Select(l => l.Text));

        var formatted = InteractiveTerminalService.FormatOutputForChat(cmd, _lastTerminalExitCode, output);
        PromptText = string.IsNullOrWhiteSpace(PromptText)
            ? formatted
            : $"{PromptText.TrimEnd()}\n\n{formatted}";
        ActiveView = "Chat";
        ShowToast("Terminal output inserted into chat composer.", "success");
    }

    private void AppendTerminalLine(string text, bool isError, bool isCommand = false)
    {
        TerminalLines.Add(new TerminalLineItem(text, isError, isCommand));
        while (TerminalLines.Count > 600)
        {
            TerminalLines.RemoveAt(0);
        }
        OnPropertyChanged(nameof(HasTerminalOutput));
    }

    // ==================== Interactive Git Workbench Commands ====================

    [RelayCommand]
    private async Task RefreshGitWorkbenchAsync()
    {
        var version = Interlocked.Increment(ref _gitWorkbenchVersion);
        var cwd = ResolveActiveWorkspaceDir();
        if (!GitService.IsGitRepository(cwd))
        {
            GitStagedFiles.Clear();
            GitUnstagedFiles.Clear();
            GitRecentCommits.Clear();
            GitStashes.Clear();
            GitWorkbenchStatusText = "Active workspace is not a Git repository.";
            IsGitWorkbenchBusy = false;
            NotifyGitWorkbenchCounts();
            return;
        }

        IsGitWorkbenchBusy = true;
        try
        {
            var entriesTask = _git.GetStatusEntriesAsync(cwd);
            var commitsTask = _git.GetRecentCommitsAsync(cwd, 12);
            var stashesTask = _git.GetStashesAsync(cwd);
            var branchTask = _git.GetCurrentBranchAsync(cwd);

            await Task.WhenAll(entriesTask, commitsTask, stashesTask, branchTask);

            // Abaikan hasil async terlambat jika refresh baru sudah dipicu atau workspace aktif telah berganti
            if (Volatile.Read(ref _gitWorkbenchVersion) != version ||
                !string.Equals(ResolveActiveWorkspaceDir(), cwd, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            GitStagedFiles.Clear();
            GitUnstagedFiles.Clear();
            foreach (var entry in entriesTask.Result)
            {
                if (entry.IsStaged) GitStagedFiles.Add(entry);
                else GitUnstagedFiles.Add(entry);
            }

            GitRecentCommits.Clear();
            foreach (var c in commitsTask.Result) GitRecentCommits.Add(c);

            GitStashes.Clear();
            foreach (var s in stashesTask.Result) GitStashes.Add(s);

            var branch = string.IsNullOrWhiteSpace(branchTask.Result) ? "HEAD" : branchTask.Result;
            GitWorkbenchStatusText = $"{branch} · {GitStagedFiles.Count} staged, {GitUnstagedFiles.Count} unstaged";
            NotifyGitWorkbenchCounts();
        }
        catch (OperationCanceledException)
        {
            // Abaikan pembatalan normal
        }
        catch (Exception ex)
        {
            _log.Error("Git", $"Failed to refresh Git workbench for '{cwd}'", ex);
            if (Volatile.Read(ref _gitWorkbenchVersion) == version)
            {
                GitWorkbenchStatusText = $"Git status failed: {ex.Message}";
            }
        }
        finally
        {
            if (Volatile.Read(ref _gitWorkbenchVersion) == version)
            {
                IsGitWorkbenchBusy = false;
            }
        }
    }

    [RelayCommand]
    private async Task StageGitFileAsync(GitFileChange? file)
    {
        if (file is null) return;
        try
        {
            var cwd = ResolveActiveWorkspaceDir();
            var (ok, msg) = await _git.StageFileAsync(cwd, file.RelativePath);
            if (!ok) ShowToast(msg, "error");
            await RefreshGitWorkbenchAsync();
        }
        catch (Exception ex)
        {
            _log.Error("Git", $"Failed to stage file '{file.RelativePath}'", ex);
            ShowToast($"Git stage failed: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private async Task UnstageGitFileAsync(GitFileChange? file)
    {
        if (file is null) return;
        try
        {
            var cwd = ResolveActiveWorkspaceDir();
            var (ok, msg) = await _git.UnstageFileAsync(cwd, file.RelativePath);
            if (!ok) ShowToast(msg, "error");
            await RefreshGitWorkbenchAsync();
        }
        catch (Exception ex)
        {
            _log.Error("Git", $"Failed to unstage file '{file.RelativePath}'", ex);
            ShowToast($"Git unstage failed: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private async Task StageAllGitAsync()
    {
        try
        {
            var cwd = ResolveActiveWorkspaceDir();
            var (ok, msg) = await _git.StageAllAsync(cwd);
            ShowToast(msg, ok ? "success" : "error");
            await RefreshGitWorkbenchAsync();
        }
        catch (Exception ex)
        {
            _log.Error("Git", "Failed to stage all git changes", ex);
            ShowToast($"Git stage all failed: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private async Task UnstageAllGitAsync()
    {
        try
        {
            var cwd = ResolveActiveWorkspaceDir();
            var (ok, msg) = await _git.UnstageAllAsync(cwd);
            ShowToast(msg, ok ? "success" : "error");
            await RefreshGitWorkbenchAsync();
        }
        catch (Exception ex)
        {
            _log.Error("Git", "Failed to unstage all git changes", ex);
            ShowToast($"Git unstage all failed: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private async Task PreviewGitFileDiffAsync(GitFileChange? file)
    {
        if (file is null) return;
        try
        {
            var cwd = ResolveActiveWorkspaceDir();
            var (ok, diffText) = await _git.GetFileDiffAsync(cwd, file.RelativePath, file.IsStaged);
            if (!ok || string.IsNullOrWhiteSpace(diffText))
            {
                ShowToast(file.IsUntracked ? $"Untracked file: {file.RelativePath}" : $"No diff available for {file.RelativePath}.", "info");
                return;
            }

            var added = 0;
            var removed = 0;
            foreach (var line in diffText.Split('\n'))
            {
                if (line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal)) added++;
                else if (line.StartsWith('-') && !line.StartsWith("---", StringComparison.Ordinal)) removed++;
            }

            var record = new FileDiffRecord
            {
                RelativePath = file.RelativePath,
                AddedLines = added,
                RemovedLines = removed,
                UnifiedDiff = diffText
            };
            UpsertSessionDiff(record);
            SelectedDiffFile = record;
            RightPanelTab = "Diff";
            IsRightPanelVisible = true;
        }
        catch (Exception ex)
        {
            _log.Error("Git", $"Failed to preview diff for '{file.RelativePath}'", ex);
            ShowToast($"Failed to preview diff: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private async Task CommitGitChangesAsync()
    {
        var msg = (GitCommitMessage ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(msg))
        {
            ShowToast("Enter a commit message first.", "warn");
            return;
        }

        var cwd = ResolveActiveWorkspaceDir();
        if (GitStagedFiles.Count == 0)
        {
            ShowToast("Stage at least one file before committing.", "warn");
            return;
        }

        IsGitWorkbenchBusy = true;
        try
        {
            var (ok, resultMsg) = await _git.CommitAsync(cwd, msg);
            ShowToast(resultMsg, ok ? "success" : "error");
            if (ok)
            {
                GitCommitMessage = string.Empty;
                await RefreshGitWorkbenchAsync();
            }
        }
        catch (Exception ex)
        {
            _log.Error("Git", "Git commit failed", ex);
            ShowToast($"Git commit failed: {ex.Message}", "error");
        }
        finally
        {
            IsGitWorkbenchBusy = false;
        }
    }

    [RelayCommand]
    private async Task GenerateAiCommitMessageAsync()
    {
        if (IsGeneratingCommitMessage) return;
        var cwd = ResolveActiveWorkspaceDir();
        if (!GitService.IsGitRepository(cwd)) return;

        IsGeneratingCommitMessage = true;
        try
        {
            var (_, diff) = await _git.GetStagedDiffAsync(cwd);
            if (string.IsNullOrWhiteSpace(diff))
            {
                (_, diff) = await _git.GetDiffTextAsync(cwd);
            }

            if (string.IsNullOrWhiteSpace(diff))
            {
                ShowToast("No staged or unstaged diff found to generate a commit message.", "warn");
                return;
            }

            // Gunakan API provider aktif jika mendukung streaming langsung; fallback ke heuristic ringkas bila CLI/offline
            var provider = SelectedProvider;
            var model = SelectedModel;
            if (provider is not null && model is not null &&
                provider.Kind is not (ProviderKind.AntigravityCli or ProviderKind.GitHubModels) &&
                provider.HasApiKey)
            {
                var snippet = diff.Length > 6000 ? diff[..6000] + "\n...[truncated]" : diff;
                var req = new AiChatRequest
                {
                    ModelId = model.Id,
                    SystemPrompt = "Write a concise Conventional Commit message (1 subject line <= 72 chars, optional short bullet body) for the provided git diff. Output ONLY the commit message without markdown fences.",
                    Messages = [new AiMessage { Role = "user", Content = snippet }]
                };

                var sb = new StringBuilder();
                await foreach (var evt in _router.StreamChatAsync(provider, req))
                {
                    if (evt.Kind == AiStreamEventKind.TextDelta) sb.Append(evt.Text);
                }

                var generated = sb.ToString().Trim().Trim('`');
                if (!string.IsNullOrWhiteSpace(generated))
                {
                    if (string.Equals(ResolveActiveWorkspaceDir(), cwd, StringComparison.OrdinalIgnoreCase))
                    {
                        GitCommitMessage = generated;
                        ShowToast("Generated commit message with AI.", "success");
                    }
                    return;
                }
            }

            if (!string.Equals(ResolveActiveWorkspaceDir(), cwd, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Fallback cepat berbasis daftar file yang diubah (tetap bekerja tanpa biaya token / offline)
            var changedNames = GitStagedFiles.Concat(GitUnstagedFiles)
                .Select(f => Path.GetFileName(f.RelativePath))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToList();

            GitCommitMessage = changedNames.Count > 0
                ? $"chore: update {string.Join(", ", changedNames)}"
                : "chore: update workspace files";
            ShowToast("Drafted commit message from changed files.", "info");
        }
        catch (Exception ex)
        {
            ShowToast($"Failed to generate commit message: {ex.Message}", "error");
        }
        finally
        {
            IsGeneratingCommitMessage = false;
        }
    }

    [RelayCommand]
    private async Task StashGitChangesAsync()
    {
        try
        {
            var cwd = ResolveActiveWorkspaceDir();
            var (ok, msg) = await _git.StashPushAsync(cwd);
            ShowToast(msg, ok ? "success" : "error");
            await RefreshGitWorkbenchAsync();
        }
        catch (Exception ex)
        {
            _log.Error("Git", "Git stash push failed", ex);
            ShowToast($"Git stash failed: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private async Task PopGitStashAsync()
    {
        try
        {
            var cwd = ResolveActiveWorkspaceDir();
            var (ok, msg) = await _git.StashPopAsync(cwd);
            ShowToast(msg, ok ? "success" : "error");
            await RefreshGitWorkbenchAsync();
        }
        catch (Exception ex)
        {
            _log.Error("Git", "Git stash pop failed", ex);
            ShowToast($"Git stash pop failed: {ex.Message}", "error");
        }
    }

    private void NotifyGitWorkbenchCounts()
    {
        OnPropertyChanged(nameof(GitStagedCount));
        OnPropertyChanged(nameof(GitUnstagedCount));
        OnPropertyChanged(nameof(HasGitStagedFiles));
        OnPropertyChanged(nameof(HasGitUnstagedFiles));
        OnPropertyChanged(nameof(HasGitCommits));
        OnPropertyChanged(nameof(HasGitStashes));
    }
}
