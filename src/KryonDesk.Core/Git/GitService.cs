using System.Diagnostics;
using System.Text;

namespace KryonDesk.Core.Git;

public sealed class GitWorktreeInfo
{
    public string Path { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
}

public sealed record GitFileChange(
    string RelativePath,
    string StatusCode,
    bool IsStaged,
    bool IsUntracked)
{
    public string DisplayStatus => IsUntracked ? "U" : StatusCode.Trim();
}

public sealed record GitCommitSummary(
    string ShortHash,
    string Subject,
    string Author,
    string RelativeDate);

public sealed record GitStashEntry(
    string Reference,
    string Message);

// Helper operasi Git lokal (deteksi repo, branch, worktree terisolasi, revert, & Interactive Git Workbench)
public sealed class GitService
{
    public static bool IsGitRepository(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return false;
        }

        var current = new DirectoryInfo(path);
        while (current is not null)
        {
            var gitEntry = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(gitEntry) || File.Exists(gitEntry))
            {
                return true;
            }
            current = current.Parent;
        }
        return false;
    }

    public async Task<string> GetCurrentBranchAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, _) = await RunGitAsync(repoPath, "rev-parse --abbrev-ref HEAD", ct);
        return code == 0 ? stdout.Trim() : string.Empty;
    }

    public async Task<List<string>> GetBranchesAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, _) = await RunGitAsync(repoPath, "branch --format=\"%(refname:short)\"", ct);
        if (code != 0) return [];
        return [.. stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    public async Task<List<GitWorktreeInfo>> GetWorktreesAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, _) = await RunGitAsync(repoPath, "worktree list --porcelain", ct);
        if (code != 0) return [];

        var list = new List<GitWorktreeInfo>();
        GitWorktreeInfo? current = null;
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                current = new GitWorktreeInfo { Path = line[9..].Trim() };
                list.Add(current);
            }
            else if (line.StartsWith("branch ", StringComparison.Ordinal) && current is not null)
            {
                var refName = line[7..].Trim();
                current.Branch = refName.StartsWith("refs/heads/", StringComparison.Ordinal) ? refName[11..] : refName;
            }
        }
        return list;
    }

    public async Task<(bool Success, string Message)> CheckoutBranchAsync(string repoPath, string branchName, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitAsync(repoPath, $"checkout \"{branchName}\"", ct);
        return code == 0 ? (true, stdout.Trim()) : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string WorktreePath, string BranchName, string Message)> CreateWorktreeAsync(
        string repoPath,
        string? customBranchName = null,
        CancellationToken ct = default)
    {
        var dirName = Path.GetFileName(repoPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var parent = Directory.GetParent(repoPath)?.FullName ?? repoPath;
        var suffix = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var branch = string.IsNullOrWhiteSpace(customBranchName) ? $"kryon-{suffix}" : customBranchName.Trim();
        var wtPath = Path.Combine(parent, $"{dirName}-{branch}");

        var (code, stdout, stderr) = await RunGitAsync(repoPath, $"worktree add -b \"{branch}\" \"{wtPath}\"", ct);
        if (code != 0)
        {
            return (false, string.Empty, branch, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
        }

        return (true, wtPath, branch, $"Created worktree on branch '{branch}'.");
    }

    public async Task<(bool Success, string Message)> GetDiffTextAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitAsync(repoPath, "diff", ct);
        return code == 0 ? (true, stdout) : (false, stderr.Trim());
    }

    public async Task<(bool Success, string Message)> RevertFileAsync(string repoPath, string relativePath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitAsync(repoPath, $"checkout -- \"{relativePath}\"", ct);
        return code == 0 ? (true, $"Reverted {relativePath}") : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    // ==================== Interactive Git Workbench Operations ====================

    public async Task<List<GitFileChange>> GetStatusEntriesAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, _) = await RunGitAsync(repoPath, "status --porcelain=v1 -uall", ct);
        return code == 0 ? ParsePorcelainStatus(stdout) : [];
    }

    internal static List<GitFileChange> ParsePorcelainStatus(string porcelainOutput)
    {
        var list = new List<GitFileChange>();
        if (string.IsNullOrEmpty(porcelainOutput)) return list;

        foreach (var rawLine in porcelainOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawLine.Length < 4) continue;
            var x = rawLine[0];
            var y = rawLine[1];
            var path = rawLine[3..].Trim().Trim('"');

            // Format rename: "old -> new"
            var arrowIdx = path.IndexOf(" -> ", StringComparison.Ordinal);
            if (arrowIdx >= 0)
            {
                path = path[(arrowIdx + 4)..].Trim().Trim('"');
            }

            if (x == '?' && y == '?')
            {
                list.Add(new GitFileChange(path, "??", IsStaged: false, IsUntracked: true));
                continue;
            }

            if (x != ' ' && x != '?')
            {
                list.Add(new GitFileChange(path, x.ToString(), IsStaged: true, IsUntracked: false));
            }
            if (y != ' ' && y != '?')
            {
                list.Add(new GitFileChange(path, y.ToString(), IsStaged: false, IsUntracked: false));
            }
        }

        return list;
    }

    public async Task<(bool Success, string Message)> StageFileAsync(string repoPath, string relativePath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitAsync(repoPath, $"add -- \"{relativePath}\"", ct);
        return code == 0 ? (true, $"Staged {relativePath}") : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string Message)> UnstageFileAsync(string repoPath, string relativePath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitAsync(repoPath, $"restore --staged -- \"{relativePath}\"", ct);
        if (code != 0)
        {
            // Fallback untuk repo awal sebelum commit pertama (HEAD belum ada)
            (code, stdout, stderr) = await RunGitAsync(repoPath, $"rm --cached -- \"{relativePath}\"", ct);
        }
        return code == 0 ? (true, $"Unstaged {relativePath}") : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string Message)> StageAllAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitAsync(repoPath, "add -A", ct);
        return code == 0 ? (true, "Staged all changes.") : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string Message)> UnstageAllAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitAsync(repoPath, "reset HEAD", ct);
        return code == 0 ? (true, "Unstaged all changes.") : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string Diff)> GetFileDiffAsync(string repoPath, string relativePath, bool staged, CancellationToken ct = default)
    {
        var args = staged ? $"diff --cached -- \"{relativePath}\"" : $"diff -- \"{relativePath}\"";
        var (code, stdout, stderr) = await RunGitAsync(repoPath, args, ct);
        return code == 0 ? (true, stdout) : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string Diff)> GetStagedDiffAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitAsync(repoPath, "diff --cached", ct);
        return code == 0 ? (true, stdout) : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string Message)> CommitAsync(string repoPath, string commitMessage, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(commitMessage))
        {
            return (false, "Commit message cannot be empty.");
        }

        var (code, stdout, stderr) = await RunGitWithStdinAsync(repoPath, "commit -F -", commitMessage.Trim(), ct);
        var combined = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
        return code == 0
            ? (true, combined.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "Committed changes.")
            : (false, string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
    }

    public async Task<List<GitCommitSummary>> GetRecentCommitsAsync(string repoPath, int limit = 15, CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 50);
        var (code, stdout, _) = await RunGitAsync(repoPath, $"log -n {safeLimit} --format=\"%h|%s|%an|%ar\"", ct);
        if (code != 0 || string.IsNullOrWhiteSpace(stdout)) return [];

        var list = new List<GitCommitSummary>();
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('|', 4);
            if (parts.Length >= 4)
            {
                list.Add(new GitCommitSummary(parts[0], parts[1], parts[2], parts[3]));
            }
        }
        return list;
    }

    public async Task<List<GitStashEntry>> GetStashesAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, _) = await RunGitAsync(repoPath, "stash list --format=\"%gd|%gs\"", ct);
        if (code != 0 || string.IsNullOrWhiteSpace(stdout)) return [];

        var list = new List<GitStashEntry>();
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('|', 2);
            if (parts.Length == 2)
            {
                list.Add(new GitStashEntry(parts[0], parts[1]));
            }
        }
        return list;
    }

    public async Task<(bool Success, string Message)> StashPushAsync(string repoPath, string? message = null, CancellationToken ct = default)
    {
        var safeMsg = string.IsNullOrWhiteSpace(message) ? "KryonDesk WIP" : message.Trim().Replace("\"", "'");
        var (code, stdout, stderr) = await RunGitAsync(repoPath, $"stash push -u -m \"{safeMsg}\"", ct);
        return code == 0
            ? (true, string.IsNullOrWhiteSpace(stdout) ? "Stashed working changes." : stdout.Trim())
            : (false, string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
    }

    public async Task<(bool Success, string Message)> StashPopAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitAsync(repoPath, "stash pop", ct);
        return code == 0
            ? (true, "Popped latest stash.")
            : (false, string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunGitWithStdinAsync(
        string workDir,
        string args,
        string stdinContent,
        CancellationToken ct)
    {
        if (!Directory.Exists(workDir))
        {
            return (-1, string.Empty, "Directory does not exist.");
        }

        var psi = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = workDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi);
        if (proc is null) return (-1, string.Empty, "Failed to start git.");

        await proc.StandardInput.WriteAsync(stdinContent.AsMemory(), ct);
        proc.StandardInput.Close();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await Task.WhenAll(stdoutTask, stderrTask);
        await proc.WaitForExitAsync(ct);

        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    internal static async Task<(int ExitCode, string StdOut, string StdErr)> RunGitAsync(
        string workDir,
        string args,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        if (!Directory.Exists(workDir))
        {
            return (-1, string.Empty, "Directory does not exist.");
        }

        var psi = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (ct.IsCancellationRequested)
        {
            return (-1, string.Empty, "Git operation cancelled or timed out.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null) return (-1, string.Empty, "Failed to start git.");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await Task.WhenAll(stdoutTask, stderrTask);
            await proc.WaitForExitAsync(timeoutCts.Token);

            return (proc.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (OperationCanceledException)
        {
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(1500);
                    }
                }
                catch { }
            }
            return (-1, string.Empty, "Git operation cancelled or timed out.");
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }
        finally
        {
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(1500);
                    }
                }
                catch { }
                proc.Dispose();
            }
        }
    }
}
