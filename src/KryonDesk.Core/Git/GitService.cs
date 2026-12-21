using System.Diagnostics;
using System.Text;

namespace KryonDesk.Core.Git;

public sealed class GitWorktreeInfo
{
    public string Path { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
}

// Helper operasi Git lokal (deteksi repo, branch, worktree terisolasi, revert)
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
