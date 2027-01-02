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
    // ==================== Project, Host, Git Commands ====================

    public void AddProjectFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        var full = Path.GetFullPath(folderPath);
        var existing = _projects.FirstOrDefault(p => p.LocalPath.Equals(full, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.LastOpenedAt = DateTimeOffset.UtcNow;
            if (ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
            {
                SelectedProject = existing;
            }
            else
            {
                ShowToast($"Project '{existing.Name}' is already added. Finish or stop generation to switch.", "warn");
            }
        }
        else
        {
            var proj = new ProjectItem
            {
                Name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                LocalPath = full,
                HostMode = HostMode.Local,
                LastOpenedAt = DateTimeOffset.UtcNow
            };
            _projects.Add(proj);
            if (ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
            {
                SelectedProject = proj;
                ShowToast($"Added project '{proj.Name}'.", "success");
            }
            else
            {
                ShowToast($"Added project '{proj.Name}' (active project stays locked during generation).", "info");
            }
        }
        _store.SaveProjects(_projects);
        RebuildSidebarCollections();
    }

    [RelayCommand]
    private void RemoveProject(ProjectGroupViewModel group)
    {
        if (!ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating) &&
            SelectedProject?.Id == group.Project.Id)
        {
            ShowToast("Wait for the active response to finish or stop it before removing the active project.", "warn");
            return;
        }

        AskConfirm("Remove Project", $"Remove '{group.Project.Name}' from sidebar? Files on disk will NOT be touched.", () =>
        {
            _projects.RemoveAll(p => p.Id == group.Project.Id);
            _store.SaveProjects(_projects);
            if (SelectedProject?.Id == group.Project.Id)
            {
                SelectedProject = null;
            }
            RebuildSidebarCollections();
            ShowToast($"Removed '{group.Project.Name}' from sidebar.", "info");
        });
    }

    [RelayCommand]
    private void SelectProject(ProjectItem? project)
    {
        if (!ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
        {
            ShowToast("Wait for the active response to finish or stop it before switching projects.", "warn");
            return;
        }

        SelectedProject = project;
        if (project is not null)
        {
            project.LastOpenedAt = DateTimeOffset.UtcNow;
            _store.SaveProjects(_projects);
        }
    }

    [RelayCommand]
    private void SelectLocalHost()
    {
        if (!ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
        {
            ShowToast("Wait for the active response to finish or stop it before switching hosts.", "warn");
            return;
        }

        SelectedHostMode = HostMode.Local;
        SelectedSshHost = null;
        _activeConversation.HostMode = HostMode.Local;
        _activeConversation.SshHostId = null;
        ShowToast("Switched to local computer.", "info");
    }

    [RelayCommand]
    private void SelectSshHost(SshHostConfig host)
    {
        if (!ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
        {
            ShowToast("Wait for the active response to finish or stop it before switching hosts.", "warn");
            return;
        }

        SelectedHostMode = HostMode.Ssh;
        SelectedSshHost = host;
        _activeConversation.HostMode = HostMode.Ssh;
        _activeConversation.SshHostId = host.Id;
        ShowToast($"Switched to SSH host '{host.Name}'.", "info");
    }

    [RelayCommand]
    private async Task CheckoutBranchAsync(string branch)
    {
        if (!ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
        {
            ShowToast("Wait for the active response to finish or stop it before switching branches.", "warn");
            return;
        }

        if (SelectedProject is null || string.IsNullOrWhiteSpace(branch)) return;
        var targetWorkspaceDir = ResolveActiveWorkspaceDir();
        if (string.IsNullOrWhiteSpace(targetWorkspaceDir) || !Directory.Exists(targetWorkspaceDir))
        {
            targetWorkspaceDir = SelectedProject.LocalPath;
        }
        var targetConversation = _activeConversation;
        try
        {
            var (ok, msg) = await _git.CheckoutBranchAsync(targetWorkspaceDir, branch);
            if (ok)
            {
                if (ReferenceEquals(_activeConversation, targetConversation) &&
                    string.Equals(ResolveActiveWorkspaceDir(), targetWorkspaceDir, StringComparison.OrdinalIgnoreCase))
                {
                    ActiveBranchDisplay = branch;
                    _activeConversation.GitBranch = branch;
                    PersistActiveConversationMetadataIfSaved();
                    if (IsRightPanelVisible && IsGitTab)
                    {
                        FireAndForget(RefreshGitWorkbenchAsync(), nameof(RefreshGitWorkbenchAsync));
                    }
                }
                ShowToast($"Checked out '{branch}'.", "success");
            }
            else
            {
                ShowToast($"Git checkout failed: {msg}", "error");
            }
        }
        catch (Exception ex)
        {
            _log.Error("Git", $"Checkout branch '{branch}' failed", ex);
            ShowToast($"Git checkout failed: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private async Task CreateWorktreeAsync()
    {
        if (!ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
        {
            ShowToast("Wait for the active response to finish or stop it before creating a worktree.", "warn");
            return;
        }

        if (SelectedProject is null || !IsActiveProjectGitRepo)
        {
            ShowToast("Worktrees are available for Git repositories.", "warn");
            return;
        }

        var targetConversation = _activeConversation;
        var targetProjectPath = SelectedProject.LocalPath;
        try
        {
            var (ok, wtPath, branch, msg) = await _git.CreateWorktreeAsync(targetProjectPath);
            if (ok)
            {
                if (ReferenceEquals(_activeConversation, targetConversation))
                {
                    _activeConversation.WorktreePath = wtPath;
                    _activeConversation.GitBranch = branch;
                    ActiveBranchDisplay = branch;
                    PersistActiveConversationMetadataIfSaved();
                    OnFileBrowserContextChanged();
                    FireAndForget(RefreshGitInfoAsync(targetProjectPath), nameof(RefreshGitInfoAsync));
                    if (IsRightPanelVisible && IsGitTab)
                    {
                        FireAndForget(RefreshGitWorkbenchAsync(), nameof(RefreshGitWorkbenchAsync));
                    }
                }
                ShowToast(msg, "success");
            }
            else
            {
                ShowToast($"Worktree failed: {msg}", "error");
            }
        }
        catch (Exception ex)
        {
            _log.Error("Git", "Create worktree failed", ex);
            ShowToast($"Worktree failed: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private void OpenInIde()
    {
        var target = _activeConversation.WorktreePath ?? SelectedProject?.LocalPath ?? AppFolder;
        if (!Directory.Exists(target))
        {
            ShowToast("Target folder does not exist.", "warn");
            return;
        }

        var command = string.IsNullOrWhiteSpace(PreferredIdeCommand) ? "zed" : PreferredIdeCommand.Trim();
        var candidates = new List<string> { command };
        if (command.Equals("zed", StringComparison.OrdinalIgnoreCase) ||
            command.Equals("zed.exe", StringComparison.OrdinalIgnoreCase))
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed", "bin", "zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed", "Zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed Preview", "bin", "zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed Preview", "Zed.exe"));
            }
        }

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Path.IsPathRooted(candidate) && !File.Exists(candidate))
            {
                continue;
            }

            try
            {
                var psi = new ProcessStartInfo(candidate, $"\"{target}\"")
                {
                    UseShellExecute = true
                };
                if (candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    psi.CreateNoWindow = true;
                }
                Process.Start(psi);
                return;
            }
            catch
            {
                // Coba kandidat path berikutnya
            }
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
            ShowToast($"IDE '{command}' not found. Opened folder in Explorer.", "warn");
        }
        catch (Exception ex)
        {
            ShowToast($"Failed to open IDE: {ex.Message}", "error");
        }
    }

    // Ekstensi file teks/kode yang aman dibuka di Notepad bila Preferred IDE tidak ditemukan (tanpa mengeksekusi script)
    private static readonly HashSet<string> SafeTextFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csx", ".fs", ".vb", ".axaml", ".xaml", ".xml", ".csproj", ".fsproj", ".slnx", ".sln",
        ".props", ".targets", ".manifest", ".config", ".json", ".jsonc", ".yml", ".yaml", ".toml", ".ini",
        ".env", ".gitignore", ".editorconfig", ".md", ".markdown", ".mdx", ".txt", ".log", ".csv", ".tsv",
        ".ps1", ".psm1", ".psd1", ".sh", ".bash", ".zsh", ".bat", ".cmd",
        ".js", ".mjs", ".cjs", ".jsx", ".ts", ".mts", ".cts", ".tsx",
        ".py", ".go", ".rs", ".java", ".kt", ".kts", ".c", ".h", ".cpp", ".hpp",
        ".html", ".htm", ".css", ".scss", ".less", ".sql", ".svg", ".dockerfile"
    };

    public void OpenLocalFileInEditor(string localPath, int? startLine = null, int? endLine = null)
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

        // Batasi pembukaan link file:// hanya pada workspace/proyek terdaftar serta folder aplikasi/data
        if (!IsPathInsideAnyTrustedRoot(fullPath))
        {
            _log.Warn("Security", $"Blocked opening file outside workspace folders: {fullPath}");
            ShowToast("Blocked opening file outside workspace folders.", "warn");
            return;
        }

        var command = string.IsNullOrWhiteSpace(PreferredIdeCommand) ? "zed" : PreferredIdeCommand.Trim();
        var lineArg = startLine.HasValue && startLine.Value >= 1 ? startLine.Value : (int?)null;
        if (TryLaunchInPreferredIde(command, fullPath, isFile, lineArg))
        {
            return;
        }

        try
        {
            if (isDir)
            {
                var expPsi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                expPsi.ArgumentList.Add(fullPath);
                Process.Start(expPsi);
                return;
            }

            var fileName = Path.GetFileName(fullPath);
            var ext = Path.GetExtension(fullPath);
            var isText = SafeTextFileExtensions.Contains(ext)
                         || fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase)
                         || fileName.Equals("Makefile", StringComparison.OrdinalIgnoreCase)
                         || fileName.Equals(".gitignore", StringComparison.OrdinalIgnoreCase)
                         || fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase)
                         || fileName.Equals(".env", StringComparison.OrdinalIgnoreCase);

            if (isText)
            {
                // Buka file teks/script di Notepad agar file seperti .ps1/.bat/.js tidak pernah dieksekusi otomatis
                var notePsi = new ProcessStartInfo("notepad.exe") { UseShellExecute = false };
                notePsi.ArgumentList.Add(fullPath);
                Process.Start(notePsi);
            }
            else
            {
                var expPsi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                expPsi.ArgumentList.Add($"/select,{fullPath}");
                Process.Start(expPsi);
            }
        }
        catch (Exception ex)
        {
            _log.Error("UI", $"Failed to open local file '{fullPath}'", ex);
            ShowToast($"Failed to open file: {ex.Message}", "error");
        }
    }

    private bool IsPathInsideAnyTrustedRoot(string fullPath)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(_activeConversation?.WorktreePath))
        {
            roots.Add(_activeConversation.WorktreePath);
        }
        if (!string.IsNullOrWhiteSpace(SelectedProject?.LocalPath))
        {
            roots.Add(SelectedProject.LocalPath);
        }
        foreach (var p in _projects)
        {
            if (!string.IsNullOrWhiteSpace(p.LocalPath))
            {
                roots.Add(p.LocalPath);
            }
        }
        if (!string.IsNullOrWhiteSpace(AppFolder)) roots.Add(AppFolder);
        if (!string.IsNullOrWhiteSpace(DataFolder)) roots.Add(DataFolder);

        foreach (var rawRoot in roots)
        {
            try
            {
                var rootFull = Path.GetFullPath(rawRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (fullPath.Equals(rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                var prefix = rootFull + Path.DirectorySeparatorChar;
                if (fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // Abaikan root path yang tidak valid
            }
        }

        return false;
    }

    private static bool TryLaunchInPreferredIde(string command, string fullPath, bool isFile, int? startLine)
    {
        var candidates = new List<string> { command };
        if (command.Equals("zed", StringComparison.OrdinalIgnoreCase) ||
            command.Equals("zed.exe", StringComparison.OrdinalIgnoreCase))
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed", "bin", "zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed", "Zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed Preview", "bin", "zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed Preview", "Zed.exe"));
            }
        }

        var pathWithLine = isFile && startLine.HasValue ? $"{fullPath}:{startLine.Value}" : fullPath;
        var baseName = Path.GetFileNameWithoutExtension(command).ToLowerInvariant();
        var isZed = baseName is "zed";
        var isVsCodeFamily = baseName is "code" or "cursor" or "windsurf";

        foreach (var rawCandidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var resolved = ResolveExecutableOnPath(rawCandidate);
            if (resolved is null)
            {
                continue;
            }

            try
            {
                var ext = Path.GetExtension(resolved);
                var isBatch = ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                              ext.Equals(".bat", StringComparison.OrdinalIgnoreCase);

                var ideArgs = new List<string>();
                if (isVsCodeFamily && isFile)
                {
                    ideArgs.Add("-g");
                    ideArgs.Add(pathWithLine);
                }
                else if (isZed && isFile)
                {
                    ideArgs.Add(pathWithLine);
                }
                else
                {
                    ideArgs.Add(fullPath);
                }

                ProcessStartInfo psi;
                if (isBatch)
                {
                    psi = new ProcessStartInfo("cmd.exe")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    psi.ArgumentList.Add("/d");
                    psi.ArgumentList.Add("/v:off");
                    psi.ArgumentList.Add("/c");
                    psi.ArgumentList.Add(resolved);
                    foreach (var a in ideArgs) psi.ArgumentList.Add(a);
                }
                else
                {
                    psi = new ProcessStartInfo(resolved)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    foreach (var a in ideArgs) psi.ArgumentList.Add(a);
                }

                Process.Start(psi);
                return true;
            }
            catch
            {
                // Coba kandidat executable berikutnya
            }
        }

        return false;
    }

    private static string? ResolveExecutableOnPath(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        if (Path.IsPathRooted(command))
        {
            return File.Exists(command) ? command : null;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var hasExt = !string.IsNullOrEmpty(Path.GetExtension(command));
        var probeExts = hasExt ? new[] { string.Empty } : [".exe", ".cmd", ".bat"];

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in probeExts)
            {
                try
                {
                    var full = Path.Combine(dir, command + ext);
                    if (File.Exists(full))
                    {
                        return full;
                    }
                }
                catch { }
            }
        }

        return null;
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DataFolder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, "error");
        }
    }

    [RelayCommand]
    private void ToggleProjectExpand(ProjectGroupViewModel group)
        => group.IsExpanded = !group.IsExpanded;

    [RelayCommand]
    private void ToggleProjectsSection()
        => IsProjectsSectionExpanded = !IsProjectsSectionExpanded;

    [RelayCommand]
    private void ToggleConversationsSection()
        => IsConversationsSectionExpanded = !IsConversationsSectionExpanded;

    [RelayCommand]
    private void OpenRenameConversation(ConversationListItemViewModel item)
    {
        _renameTarget = item.Record;
        RenameConversationTitle = item.Title;
        IsRenameModalOpen = true;
    }

    [RelayCommand]
    private void ConfirmRenameConversation()
    {
        if (_renameTarget is null)
        {
            IsRenameModalOpen = false;
            return;
        }

        var trimmed = RenameConversationTitle.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            ShowToast("Conversation title cannot be empty.", "warn");
            return;
        }

        _renameTarget.Title = trimmed;
        _renameTarget.HasCustomTitle = true;
        _store.SaveConversation(_renameTarget, touchTimestamp: false);
        IsRenameModalOpen = false;
        _renameTarget = null;
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));
        RebuildSidebarCollections();
        ShowToast("Conversation renamed.", "success");
    }

    [RelayCommand]
    private void CancelRenameConversation()
    {
        IsRenameModalOpen = false;
        _renameTarget = null;
    }

    [RelayCommand]
    private void ToggleSegmentExpand(AssistantSegmentViewModel seg)
        => seg.IsExpanded = !seg.IsExpanded;

    [RelayCommand]
    private void ToggleSegmentReasoning(AssistantSegmentViewModel seg)
        => seg.IsReasoningExpanded = !seg.IsReasoningExpanded;

    [RelayCommand]
    private void NewStandaloneConversation()
    {
        // Jangan kosongkan SelectedProject sebelum menukar _activeConversation agar ProjectId percakapan lama tidak terhapus di disk
        NewConversationCore(project: null, clearProject: true);
    }

    [RelayCommand]
    private void TogglePinProject(ProjectGroupViewModel group)
    {
        group.Project.IsPinned = !group.Project.IsPinned;
        group.IsPinned = group.Project.IsPinned;
        _store.SaveProjects(_projects);
        RebuildSidebarCollections();
    }

    [RelayCommand]
    private void TogglePinConversation(ConversationListItemViewModel item)
    {
        item.Record.IsPinned = !item.Record.IsPinned;
        item.IsPinned = item.Record.IsPinned;
        _store.SaveConversation(item.Record, touchTimestamp: false);
        RebuildSidebarCollections();
    }

    // ==================== Model & Permission Selection ====================

    [RelayCommand]
    private void SelectModel(ModelDescriptor model)
    {
        SelectModelWithEffort(model, GetModelEffort(model));
    }

    public void SelectModelWithEffort(ModelDescriptor model, ThinkingEffort effort)
    {
        var resolved = ModelEffortDetector.ResolveEffort(model, effort);
        var key = GetModelEffortKey(model);
        _settings.ModelEfforts[key] = resolved;
        SelectedProvider = _providers.FirstOrDefault(p => p.Id == model.ProviderId) ?? SelectedProvider;
        SelectedModel = model;
        SelectedThinkingEffort = resolved;

        _activeConversation.ProviderId = SelectedProvider?.Id;
        _activeConversation.ModelId = model.Id;
        _activeConversation.ThinkingEffort = resolved;
        _settings.DefaultProviderId = SelectedProvider?.Id;
        _settings.DefaultModelId = model.Id;
        _settings.DefaultThinkingEffort = resolved;
        _store.SaveSettings(_settings);

        RefreshModelGroupSelectionState();
        OnPropertyChanged(nameof(ActiveModelLabel));
    }

    [RelayCommand]
    private void SetWorkspaceMode(string mode)
    {
        if (Enum.TryParse<WorkspaceMode>(mode, ignoreCase: true, out var parsed))
        {
            SelectedWorkspaceMode = parsed;
            _settings.DefaultWorkspaceMode = parsed;
            _store.SaveSettings(_settings);
        }
    }

    [RelayCommand]
    private void SetPermissionMode(string mode)
    {
        if (Enum.TryParse<PermissionMode>(mode, ignoreCase: true, out var parsed))
        {
            SelectedPermissionMode = parsed;
            _settings.DefaultPermissionMode = parsed;
            _store.SaveSettings(_settings);
        }
    }

    [RelayCommand]
    private void OpenSettings(string tab = "Accounts")
    {
        var sameTab = string.Equals(SettingsTab, tab, StringComparison.Ordinal);
        SettingsTab = tab;
        IsSettingsOpen = true;
        if (sameTab)
        {
            RefreshActiveSettingsTabData(tab);
        }
    }

    [RelayCommand]
    private void CloseSettings() => IsSettingsOpen = false;

    [RelayCommand]
    private void OpenAbout() => IsAboutOpen = true;

    [RelayCommand]
    private void CloseAbout() => IsAboutOpen = false;

    [RelayCommand]
    private void ToggleSearch()
    {
        IsSearchOpen = !IsSearchOpen;
        if (IsSearchOpen) RebuildSearchResults();
    }

}
