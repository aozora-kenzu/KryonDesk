using System.Diagnostics;
using System.Text;
using KryonDesk.Core.Git;
using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;

namespace KryonDesk.Core.Agent;

// Layanan eksekusi Multi-Agent Swarm secara paralel menggunakan Git worktree terisolasi
public sealed class ParallelSwarmService
{
    public const int MaxWorkers = 6;

    private readonly AgentOrchestrator _orchestrator;
    private readonly GitService _git;
    private readonly AppLogService _log;

    public ParallelSwarmService(AgentOrchestrator orchestrator, GitService git, AppLogService log)
    {
        _orchestrator = orchestrator;
        _git = git;
        _log = log;
    }

    public static string BuildSwarmBranchName(string roleName, string runId, int index)
    {
        var safeRun = SanitizeSlug(runId, 8, "run");
        var safeRole = SanitizeSlug(roleName, 20, "worker");
        return $"swarm-{safeRun}-{index}-{safeRole}";
    }

    public async Task<IReadOnlyList<SwarmWorkerResult>> RunParallelAsync(SwarmRunRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Tasks.Count == 0 || request.Tasks.Count > MaxWorkers)
        {
            throw new ArgumentException($"Swarm requires between 1 and {MaxWorkers} tasks.", nameof(request));
        }

        var runId = Guid.NewGuid().ToString("N")[..6];
        var canIsolate = request.UseIsolatedWorktrees && GitService.IsGitRepository(request.WorkspaceRoot);
        var prepared = new List<(SwarmTaskSpec Task, SwarmWorkerResult Result)>(request.Tasks.Count);

        // Langkah A: buat Git worktree secara berurutan agar tidak terjadi bentrokan .git/index.lock
        for (var i = 0; i < request.Tasks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var task = request.Tasks[i];
            var result = new SwarmWorkerResult
            {
                TaskId = task.Id,
                RoleName = string.IsNullOrWhiteSpace(task.RoleName) ? $"Worker {i + 1}" : task.RoleName.Trim(),
                Prompt = task.Prompt.Trim(),
                WorktreePath = request.WorkspaceRoot,
                UsedIsolatedWorktree = false,
                Status = SwarmWorkerStatus.Queued
            };

            if (canIsolate)
            {
                var branchName = BuildSwarmBranchName(result.RoleName, runId, i + 1);
                request.OnWorkerProgress?.Invoke(new SwarmWorkerProgress(
                    task.Id,
                    SwarmWorkerStatus.CreatingWorktree,
                    $"Creating worktree '{branchName}'...",
                    BranchName: branchName));

                var wt = await _git.CreateWorktreeAsync(request.WorkspaceRoot, branchName, ct);
                if (wt.Success)
                {
                    result.WorktreePath = wt.WorktreePath;
                    result.BranchName = wt.BranchName;
                    result.UsedIsolatedWorktree = true;
                }
                else
                {
                    result.Status = SwarmWorkerStatus.Failed;
                    result.ErrorMessage = $"Failed to create isolated worktree: {wt.Message}";
                    request.OnWorkerProgress?.Invoke(new SwarmWorkerProgress(
                        task.Id,
                        SwarmWorkerStatus.Failed,
                        result.ErrorMessage));
                    _log.Warn("Swarm", $"Worker '{result.RoleName}' failed creating worktree: {wt.Message}");
                }
            }

            prepared.Add((task, result));
        }

        // Langkah B: jalankan seluruh worker siap pakai secara paralel
        var workerTasks = prepared.Select(item => RunSingleWorkerAsync(request, item.Task, item.Result, ct)).ToList();
        await Task.WhenAll(workerTasks);

        return prepared.Select(p => p.Result).ToList();
    }

    private async Task RunSingleWorkerAsync(
        SwarmRunRequest request,
        SwarmTaskSpec task,
        SwarmWorkerResult result,
        CancellationToken ct)
    {
        if (result.Status == SwarmWorkerStatus.Failed)
        {
            return;
        }

        var sw = Stopwatch.StartNew();
        var stepsById = new Dictionary<string, AgentStepItem>(StringComparer.Ordinal);
        var diffsByPath = new Dictionary<string, FileDiffRecord>(StringComparer.OrdinalIgnoreCase);
        var sync = new Lock();

        request.OnWorkerProgress?.Invoke(new SwarmWorkerProgress(
            task.Id,
            SwarmWorkerStatus.Running,
            result.UsedIsolatedWorktree
                ? $"Running in isolated worktree ({result.BranchName})..."
                : "Running in workspace...",
            WorktreePath: result.WorktreePath,
            BranchName: result.BranchName));

        try
        {
            var effectivePermission = result.UsedIsolatedWorktree
                ? PermissionMode.Auto
                : request.PermissionMode;

            var rolePrompt = $"[Swarm Worker Role: {result.RoleName}]\n\n{result.Prompt}";
            var ctx = new AgentRunContext
            {
                Provider = request.Provider,
                ModelId = request.ModelId,
                ModelDescriptor = request.ModelDescriptor,
                ThinkingEffort = request.ThinkingEffort,
                WorkspaceMode = WorkspaceMode.Agent,
                History = [new ChatMessage { Role = "user", Content = rolePrompt }],
                ProjectId = request.ProjectId,
                ProjectName = request.ProjectName,
                WorkspaceRoot = result.WorktreePath,
                DataDirectory = request.DataDirectory,
                HostMode = HostMode.Local,
                PermissionMode = effectivePermission,
                EnabledPlugins = [.. request.EnabledPlugins],
                EnabledConnectors = [.. request.EnabledConnectors],
                SystemPromptOverride = request.SystemPromptOverride,
                ProjectContextPrompt = request.ProjectContextPrompt,
                MaxSteps = Math.Clamp(request.MaxStepsPerWorker, 1, 25),
                SessionApprovedTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                OnStepUpdated = step =>
                {
                    int stepCount;
                    int diffCount;
                    lock (sync)
                    {
                        stepsById[step.Id] = step;
                        stepCount = stepsById.Count;
                        diffCount = diffsByPath.Count;
                    }
                    request.OnWorkerProgress?.Invoke(new SwarmWorkerProgress(
                        task.Id,
                        SwarmWorkerStatus.Running,
                        step.Summary,
                        WorktreePath: result.WorktreePath,
                        BranchName: result.BranchName,
                        StepCount: stepCount,
                        DiffCount: diffCount));
                },
                OnDiffRecorded = diff =>
                {
                    int stepCount;
                    int diffCount;
                    lock (sync)
                    {
                        var key = string.IsNullOrWhiteSpace(diff.RelativePath) ? diff.FullPath : diff.RelativePath;
                        diffsByPath[key] = diff;
                        stepCount = stepsById.Count;
                        diffCount = diffsByPath.Count;
                    }
                    request.OnWorkerProgress?.Invoke(new SwarmWorkerProgress(
                        task.Id,
                        SwarmWorkerStatus.Running,
                        $"Updated {diff.RelativePath}",
                        WorktreePath: result.WorktreePath,
                        BranchName: result.BranchName,
                        StepCount: stepCount,
                        DiffCount: diffCount));
                },
                OnApprovalRequested = (req, _) => Task.FromResult(
                    result.UsedIsolatedWorktree && req.RiskLevel != ToolRiskLevel.ShellSensitive
                        ? ToolApprovalDecision.ApproveSession
                        : ToolApprovalDecision.Deny)
            };

            var assistantMsg = await _orchestrator.RunTurnAsync(ctx, ct);
            result.ResponseText = assistantMsg.Content;
            result.Usage = assistantMsg.Usage;
            result.Steps = assistantMsg.Steps.Count > 0 ? assistantMsg.Steps : [.. stepsById.Values];
            result.FileDiffs = assistantMsg.FileDiffs.Count > 0 ? assistantMsg.FileDiffs : [.. diffsByPath.Values];

            // Jika worker memodifikasi file lewat command terminal di worktree terisolasi, deteksi lewat git status
            if (result.UsedIsolatedWorktree && result.FileDiffs.Count == 0 && Directory.Exists(result.WorktreePath))
            {
                var statusEntries = await _git.GetStatusEntriesAsync(result.WorktreePath, ct);
                foreach (var entry in statusEntries)
                {
                    var diffRes = await _git.GetFileDiffAsync(result.WorktreePath, entry.RelativePath, staged: false, ct);
                    var fullPath = Path.Combine(result.WorktreePath, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                    result.FileDiffs.Add(new FileDiffRecord
                    {
                        RelativePath = entry.RelativePath,
                        FullPath = fullPath,
                        UnifiedDiff = diffRes.Success ? diffRes.Diff : string.Empty,
                        IsNewFile = entry.IsUntracked
                    });
                }
            }

            result.Status = assistantMsg.IsError ? SwarmWorkerStatus.Failed : SwarmWorkerStatus.Completed;
            if (assistantMsg.IsError)
            {
                result.ErrorMessage = assistantMsg.Content;
            }

            request.OnWorkerProgress?.Invoke(new SwarmWorkerProgress(
                task.Id,
                result.Status,
                result.Status == SwarmWorkerStatus.Completed
                    ? $"Completed ({result.FileDiffs.Count} file(s) changed)"
                    : "Completed with errors",
                WorktreePath: result.WorktreePath,
                BranchName: result.BranchName,
                StepCount: result.Steps.Count,
                DiffCount: result.FileDiffs.Count));
        }
        catch (OperationCanceledException)
        {
            result.Status = SwarmWorkerStatus.Cancelled;
            result.ErrorMessage = "Cancelled by user.";
            request.OnWorkerProgress?.Invoke(new SwarmWorkerProgress(
                task.Id,
                SwarmWorkerStatus.Cancelled,
                "Cancelled",
                WorktreePath: result.WorktreePath,
                BranchName: result.BranchName));
        }
        catch (Exception ex)
        {
            result.Status = SwarmWorkerStatus.Failed;
            result.ErrorMessage = ex.Message;
            _log.Error("Swarm", $"Worker '{result.RoleName}' failed", ex);
            request.OnWorkerProgress?.Invoke(new SwarmWorkerProgress(
                task.Id,
                SwarmWorkerStatus.Failed,
                ex.Message,
                WorktreePath: result.WorktreePath,
                BranchName: result.BranchName));
        }
        finally
        {
            sw.Stop();
            result.DurationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
        }
    }

    // Menerapkan perubahan file dari satu worker kembali ke workspace utama dengan validasi containment ketat
    public static (int AppliedFiles, List<string> Errors) ApplyWorkerChangesToWorkspace(
        string mainWorkspaceRoot,
        SwarmWorkerResult worker)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(mainWorkspaceRoot) || !Directory.Exists(mainWorkspaceRoot))
        {
            errors.Add("Main workspace directory does not exist.");
            return (0, errors);
        }

        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mainWorkspaceRoot));
        var rootWithSep = normalizedRoot + Path.DirectorySeparatorChar;
        var applied = 0;

        foreach (var diff in worker.FileDiffs)
        {
            var rel = (diff.RelativePath ?? string.Empty).Replace('\\', '/').Trim();
            if (string.IsNullOrWhiteSpace(rel))
            {
                errors.Add("Skipped empty relative path.");
                continue;
            }
            if (Path.IsPathRooted(rel) || rel.StartsWith('/') || rel.Contains("..", StringComparison.Ordinal))
            {
                errors.Add($"Rejected unsafe path '{rel}'.");
                continue;
            }
            if (rel.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Rejected protected Git metadata path '{rel}'.");
                continue;
            }

            var targetPath = Path.GetFullPath(Path.Combine(normalizedRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Rejected path escaping workspace: '{rel}'.");
                continue;
            }

            try
            {
                if (IsReparsePointOnChain(normalizedRoot, targetPath))
                {
                    errors.Add($"Rejected symlink/reparse point path: '{rel}'.");
                    continue;
                }

                var targetDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrWhiteSpace(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }

                var srcPath = !string.IsNullOrWhiteSpace(worker.WorktreePath)
                    ? Path.GetFullPath(Path.Combine(worker.WorktreePath, rel.Replace('/', Path.DirectorySeparatorChar)))
                    : string.Empty;

                if (worker.UsedIsolatedWorktree &&
                    !string.IsNullOrWhiteSpace(srcPath) &&
                    File.Exists(srcPath) &&
                    !File.GetAttributes(srcPath).HasFlag(FileAttributes.ReparsePoint))
                {
                    File.Copy(srcPath, targetPath, overwrite: true);
                    applied++;
                }
                else
                {
                    File.WriteAllText(targetPath, diff.AfterContent ?? string.Empty, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    applied++;
                }
            }
            catch (Exception ex)
            {
                errors.Add($"Failed to apply '{rel}': {ex.Message}");
            }
        }

        return (applied, errors);
    }

    public async Task<(int RemovedCount, List<string> Errors)> CleanupWorktreesAsync(
        string mainWorkspaceRoot,
        IEnumerable<SwarmWorkerResult> workers,
        CancellationToken ct = default)
    {
        var removed = 0;
        var errors = new List<string>();
        foreach (var worker in workers)
        {
            if (!worker.UsedIsolatedWorktree || string.IsNullOrWhiteSpace(worker.WorktreePath))
            {
                continue;
            }

            var res = await _git.RemoveWorktreeAsync(mainWorkspaceRoot, worker.WorktreePath, worker.BranchName, ct);
            if (res.Success)
            {
                removed++;
            }
            else
            {
                errors.Add($"{worker.RoleName}: {res.Message}");
            }
        }
        return (removed, errors);
    }

    private static bool IsReparsePointOnChain(string root, string target)
    {
        var current = target;
        while (!string.IsNullOrWhiteSpace(current) &&
               !string.Equals(Path.TrimEndingDirectorySeparator(current), root, StringComparison.OrdinalIgnoreCase))
        {
            if ((File.Exists(current) || Directory.Exists(current)) &&
                File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
            {
                return true;
            }
            current = Path.GetDirectoryName(current) ?? string.Empty;
        }
        return false;
    }

    private static string SanitizeSlug(string raw, int maxLen, string fallback)
    {
        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        var prevDash = false;
        foreach (var ch in (raw ?? string.Empty).ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (!prevDash && sb.Length > 0)
            {
                sb.Append('-');
                prevDash = true;
            }

            if (sb.Length >= maxLen) break;
        }

        var slug = sb.ToString().Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? fallback : slug;
    }
}
