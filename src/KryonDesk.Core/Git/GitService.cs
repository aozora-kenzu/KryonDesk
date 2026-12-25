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
        var (code, stdout, _) = await RunGitArgsAsync(repoPath, ["rev-parse", "--abbrev-ref", "HEAD"], ct);
        return code == 0 ? stdout.Trim() : string.Empty;
    }

    public async Task<List<string>> GetBranchesAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, _) = await RunGitArgsAsync(repoPath, ["branch", "--format=%(refname:short)"], ct);
        if (code != 0) return [];
        return [.. stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    public async Task<List<GitWorktreeInfo>> GetWorktreesAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, _) = await RunGitArgsAsync(repoPath, ["worktree", "list", "--porcelain"], ct);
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
        var trimmed = (branchName ?? string.Empty).Trim();
        if (!IsValidBranchName(trimmed))
        {
            return (false, $"Invalid branch name: '{branchName}'.");
        }

        var (code, stdout, stderr) = await RunGitArgsAsync(repoPath, ["checkout", trimmed], ct);
        return code == 0 ? (true, stdout.Trim()) : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string WorktreePath, string BranchName, string Message)> CreateWorktreeAsync(
        string repoPath,
        string? customBranchName = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            return (false, string.Empty, string.Empty, "Repository path does not exist.");
        }

        // Hapus trailing separator sebelum mencari parent agar worktree tidak tercipta di dalam repo utama
        var trimmedRepoPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoPath));
        var dirName = Path.GetFileName(trimmedRepoPath);
        var parentDir = Directory.GetParent(trimmedRepoPath);
        if (parentDir is null || string.IsNullOrWhiteSpace(dirName))
        {
            return (false, string.Empty, string.Empty, "Cannot determine parent directory for worktree.");
        }

        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentDir.FullName));
        var suffix = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var branch = string.IsNullOrWhiteSpace(customBranchName) ? $"kryon-{suffix}" : customBranchName.Trim();

        if (!IsValidWorktreeBranchName(branch))
        {
            return (false, string.Empty, branch, $"Invalid branch name: '{branch}'.");
        }

        // Ganti '/' pada nama branch menjadi '-' untuk nama folder worktree
        var safeFolderSuffix = branch.Replace('/', '-');
        var wtPath = Path.GetFullPath(Path.Combine(parent, $"{dirName}-{safeFolderSuffix}"));

        // Pastikan path worktree berada tepat satu tingkat di bawah parent dan tidak menimpa repo utama
        var wtParent = Directory.GetParent(Path.TrimEndingDirectorySeparator(wtPath))?.FullName;
        if (string.IsNullOrWhiteSpace(wtParent) ||
            !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(wtParent)), parent, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.TrimEndingDirectorySeparator(wtPath), trimmedRepoPath, StringComparison.OrdinalIgnoreCase))
        {
            return (false, string.Empty, branch, "Resolved worktree path escapes repository parent directory.");
        }

        var (code, stdout, stderr) = await RunGitArgsAsync(
            trimmedRepoPath,
            ["worktree", "add", "-b", branch, "--", wtPath],
            ct);
        if (code != 0)
        {
            return (false, string.Empty, branch, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
        }

        return (true, wtPath, branch, $"Created worktree on branch '{branch}'.");
    }

    public async Task<(bool Success, string Message)> RemoveWorktreeAsync(
        string repoPath,
        string worktreePath,
        string? branchName = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || string.IsNullOrWhiteSpace(worktreePath))
        {
            return (false, "Repository path and worktree path are required.");
        }

        var trimmedRepo = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoPath));
        var trimmedWt = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreePath));

        if (string.Equals(trimmedWt, trimmedRepo, StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Refusing to remove the main repository directory.");
        }

        var repoParent = Directory.GetParent(trimmedRepo)?.FullName;
        var wtParent = Directory.GetParent(trimmedWt)?.FullName;
        if (string.IsNullOrWhiteSpace(repoParent) ||
            string.IsNullOrWhiteSpace(wtParent) ||
            !string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(wtParent)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoParent)),
                StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Worktree path is outside the repository parent directory.");
        }

        var (code, stdout, stderr) = await RunGitArgsAsync(
            trimmedRepo,
            ["worktree", "remove", "--force", "--", trimmedWt],
            ct);

        if (code != 0)
        {
            await RunGitArgsAsync(trimmedRepo, ["worktree", "prune"], ct);
            if (Directory.Exists(trimmedWt))
            {
                return (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
            }
        }

        if (!string.IsNullOrWhiteSpace(branchName))
        {
            var trimmedBranch = branchName.Trim();
            var isDisposableBranch = trimmedBranch.StartsWith("swarm-", StringComparison.OrdinalIgnoreCase)
                                     || trimmedBranch.StartsWith("kryon-", StringComparison.OrdinalIgnoreCase);
            if (isDisposableBranch && IsValidWorktreeBranchName(trimmedBranch))
            {
                await RunGitArgsAsync(trimmedRepo, ["branch", "-D", trimmedBranch], ct);
            }
        }

        return (true, $"Removed worktree '{Path.GetFileName(trimmedWt)}'.");
    }

    public async Task<(bool Success, string Message)> GetDiffTextAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitArgsAsync(repoPath, ["diff"], ct);
        return code == 0 ? (true, stdout) : (false, stderr.Trim());
    }

    public async Task<(bool Success, string Message)> RevertFileAsync(string repoPath, string relativePath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitArgsAsync(repoPath, ["checkout", "--", relativePath], ct);
        return code == 0 ? (true, $"Reverted {relativePath}") : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    // ==================== Interactive Git Workbench Operations ====================

    public async Task<List<GitFileChange>> GetStatusEntriesAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, _) = await RunGitArgsAsync(
            repoPath,
            ["-c", "core.quotepath=false", "status", "--porcelain=v1", "-z", "-uall"],
            ct);
        return code == 0 ? ParsePorcelainStatusZ(stdout) : [];
    }

    internal static List<GitFileChange> ParsePorcelainStatusZ(string porcelainOutput)
    {
        var list = new List<GitFileChange>();
        if (string.IsNullOrEmpty(porcelainOutput)) return list;

        var entries = porcelainOutput.Split('\0');
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Length < 4 || entry[2] != ' ') continue;

            var x = entry[0];
            var y = entry[1];
            // Jangan .Trim() agar spasi sah di awal/akhir nama file tetap utuh
            var path = entry[3..];

            // Pada format -z, rename/copy (R/C) menempatkan path baru di entry ini dan path lama di entry NUL berikutnya
            if (x is 'R' or 'C' || y is 'R' or 'C')
            {
                i++;
            }

            if (path.Length == 0) continue;

            if (x == '?' && y == '?')
            {
                list.Add(new GitFileChange(path, "??", IsStaged: false, IsUntracked: true));
                continue;
            }

            if (x == '!' && y == '!')
            {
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

    internal static List<GitFileChange> ParsePorcelainStatus(string porcelainOutput)
    {
        if (string.IsNullOrEmpty(porcelainOutput)) return [];

        // Delegasikan langsung ke parser NUL bila output berasal dari --porcelain=v1 -z
        if (porcelainOutput.Contains('\0'))
        {
            return ParsePorcelainStatusZ(porcelainOutput);
        }

        var list = new List<GitFileChange>();
        foreach (var rawLine in porcelainOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawLine.Length < 4 || rawLine[2] != ' ') continue;
            var x = rawLine[0];
            var y = rawLine[1];
            var path = rawLine[3..];

            // Format rename/copy pada output berbasis baris: "old -> new"
            if (x is 'R' or 'C' || y is 'R' or 'C')
            {
                var arrowIdx = path.IndexOf(" -> ", StringComparison.Ordinal);
                if (arrowIdx >= 0)
                {
                    path = path[(arrowIdx + 4)..];
                }
            }

            if (path.Length == 0) continue;

            if (x == '?' && y == '?')
            {
                list.Add(new GitFileChange(path, "??", IsStaged: false, IsUntracked: true));
                continue;
            }

            if (x == '!' && y == '!')
            {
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
        var (code, stdout, stderr) = await RunGitArgsAsync(repoPath, ["add", "--", relativePath], ct);
        return code == 0 ? (true, $"Staged {relativePath}") : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string Message)> UnstageFileAsync(string repoPath, string relativePath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitArgsAsync(repoPath, ["restore", "--staged", "--", relativePath], ct);
        if (code != 0)
        {
            // Fallback untuk repo awal sebelum commit pertama (HEAD belum ada)
            (code, stdout, stderr) = await RunGitArgsAsync(repoPath, ["rm", "--cached", "--", relativePath], ct);
        }
        return code == 0 ? (true, $"Unstaged {relativePath}") : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string Message)> StageAllAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitArgsAsync(repoPath, ["add", "-A"], ct);
        return code == 0 ? (true, "Staged all changes.") : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string Message)> UnstageAllAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitArgsAsync(repoPath, ["reset", "HEAD"], ct);
        if (code != 0)
        {
            // Fallback untuk repo baru yang belum memiliki commit pertama (HEAD belum ada)
            (code, stdout, stderr) = await RunGitArgsAsync(repoPath, ["rm", "-r", "--cached", "."], ct);
        }
        return code == 0 ? (true, "Unstaged all changes.") : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string Diff)> GetFileDiffAsync(string repoPath, string relativePath, bool staged, CancellationToken ct = default)
    {
        string[] args = staged ? ["diff", "--cached", "--", relativePath] : ["diff", "--", relativePath];
        var (code, stdout, stderr) = await RunGitArgsAsync(repoPath, args, ct);
        return code == 0 ? (true, stdout) : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string Diff)> GetStagedDiffAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitArgsAsync(repoPath, ["diff", "--cached"], ct);
        return code == 0 ? (true, stdout) : (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
    }

    public async Task<(bool Success, string Message)> CommitAsync(string repoPath, string commitMessage, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(commitMessage))
        {
            return (false, "Commit message cannot be empty.");
        }

        var (code, stdout, stderr) = await RunGitWithStdinAsync(repoPath, ["commit", "-F", "-"], commitMessage.Trim(), ct);
        var combined = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
        return code == 0
            ? (true, combined.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "Committed changes.")
            : (false, string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
    }

    public async Task<List<GitCommitSummary>> GetRecentCommitsAsync(string repoPath, int limit = 15, CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 50);
        // Gunakan ASCII Unit Separator (%x1f) agar karakter '|' di subjek commit tidak merusak kolom
        var (code, stdout, _) = await RunGitArgsAsync(repoPath, ["log", "-n", safeLimit.ToString(), "--format=%h%x1f%s%x1f%an%x1f%ar"], ct);
        if (code != 0 || string.IsNullOrWhiteSpace(stdout)) return [];

        var list = new List<GitCommitSummary>();
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\u001f', 4);
            if (parts.Length >= 4)
            {
                list.Add(new GitCommitSummary(parts[0], parts[1], parts[2], parts[3]));
            }
        }
        return list;
    }

    public async Task<List<GitStashEntry>> GetStashesAsync(string repoPath, CancellationToken ct = default)
    {
        // Gunakan ASCII Unit Separator (%x1f) agar karakter '|' di pesan stash tidak merusak pemisahan field
        var (code, stdout, _) = await RunGitArgsAsync(repoPath, ["stash", "list", "--format=%gd%x1f%gs"], ct);
        if (code != 0 || string.IsNullOrWhiteSpace(stdout)) return [];

        var list = new List<GitStashEntry>();
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\u001f', 2);
            if (parts.Length == 2)
            {
                list.Add(new GitStashEntry(parts[0], parts[1]));
            }
        }
        return list;
    }

    public async Task<(bool Success, string Message)> StashPushAsync(string repoPath, string? message = null, CancellationToken ct = default)
    {
        var safeMsg = string.IsNullOrWhiteSpace(message) ? "KryonDesk WIP" : message.Trim();
        var (code, stdout, stderr) = await RunGitArgsAsync(repoPath, ["stash", "push", "-u", "-m", safeMsg], ct);
        return code == 0
            ? (true, string.IsNullOrWhiteSpace(stdout) ? "Stashed working changes." : stdout.Trim())
            : (false, string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
    }

    public async Task<(bool Success, string Message)> StashPopAsync(string repoPath, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitArgsAsync(repoPath, ["stash", "pop"], ct);
        return code == 0
            ? (true, "Popped latest stash.")
            : (false, string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
    }

    private static bool IsValidBranchName(string branch)
    {
        if (string.IsNullOrWhiteSpace(branch)) return false;
        if (branch.StartsWith('-') || branch.StartsWith('.') || branch.StartsWith('/')) return false;
        if (branch.EndsWith('/') || branch.EndsWith('.') || branch.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) return false;
        if (branch.Contains("..", StringComparison.Ordinal) ||
            branch.Contains("//", StringComparison.Ordinal) ||
            branch.Contains("@{", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ch in branch)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch)) return false;
            if (ch is '\\' or '~' or '^' or ':' or '?' or '*' or '[') return false;
        }

        return true;
    }

    private static bool IsValidWorktreeBranchName(string branch)
    {
        if (!IsValidBranchName(branch)) return false;
        var folderPart = branch.Replace('/', '-');
        var invalidFileChars = Path.GetInvalidFileNameChars();
        return folderPart.IndexOfAny(invalidFileChars) < 0;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunGitWithStdinAsync(
        string workDir,
        IEnumerable<string> args,
        string stdinContent,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        if (!Directory.Exists(workDir))
        {
            return (-1, string.Empty, "Directory does not exist.");
        }

        if (ct.IsCancellationRequested)
        {
            return (-1, string.Empty, "Git operation cancelled or timed out.");
        }

        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null) return (-1, string.Empty, "Failed to start git.");

            // Mulai baca stdout & stderr paralel sebelum menulis stdin untuk menghindari deadlock pipe penuh
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await proc.StandardInput.WriteAsync(stdinContent.AsMemory(), timeoutCts.Token);
                await proc.StandardInput.FlushAsync(timeoutCts.Token);
            }
            catch (IOException) when (proc.HasExited)
            {
                // Abaikan broken pipe jika proses git keluar lebih cepat
            }
            finally
            {
                try { proc.StandardInput.Close(); } catch { }
            }

            await Task.WhenAll(stdoutTask, stderrTask);
            await proc.WaitForExitAsync(timeoutCts.Token);

            return (proc.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (OperationCanceledException)
        {
            TryKillGitProcess(proc);
            return (-1, string.Empty, "Git operation cancelled or timed out.");
        }
        catch (Exception ex)
        {
            TryKillGitProcess(proc);
            return (-1, string.Empty, ex.Message);
        }
        finally
        {
            if (proc is not null)
            {
                TryKillGitProcess(proc);
                proc.Dispose();
            }
        }
    }

    private static void TryKillGitProcess(Process? proc)
    {
        if (proc is null) return;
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

    internal static Task<(int ExitCode, string StdOut, string StdErr)> RunGitArgsAsync(
        string workDir,
        IEnumerable<string> args,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        if (!Directory.Exists(workDir))
        {
            return Task.FromResult((-1, string.Empty, "Directory does not exist."));
        }

        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        return RunGitProcessAsync(psi, ct, timeout);
    }

    internal static Task<(int ExitCode, string StdOut, string StdErr)> RunGitAsync(
        string workDir,
        string args,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        if (!Directory.Exists(workDir))
        {
            return Task.FromResult((-1, string.Empty, "Directory does not exist."));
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

        return RunGitProcessAsync(psi, ct, timeout);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunGitProcessAsync(
        ProcessStartInfo psi,
        CancellationToken ct,
        TimeSpan? timeout)
    {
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
