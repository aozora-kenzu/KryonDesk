using System.Diagnostics;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Git;
using KryonDesk.Core.Models;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class ParallelSwarmTests
{
    [Fact]
    public void BuildSwarmBranchName_ProducesCleanDisposableGitBranch()
    {
        var branch = ParallelSwarmService.BuildSwarmBranchName("Backend API / Auth!", "AB12cd", 2);
        Assert.Equal("swarm-ab12cd-2-backend-api-auth", branch);

        var fallback = ParallelSwarmService.BuildSwarmBranchName("!!!", "", 1);
        Assert.Equal("swarm-run-1-worker", fallback);
    }

    [Fact]
    public void ApplyWorkerChangesToWorkspace_CopiesValidFilesAndBlocksTraversal()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"kryon-swarm-apply-{Guid.NewGuid():N}");
        var mainDir = Path.Combine(tempRoot, "main");
        var wtDir = Path.Combine(tempRoot, "wt");
        Directory.CreateDirectory(mainDir);
        Directory.CreateDirectory(Path.Combine(wtDir, "src"));
        try
        {
            File.WriteAllText(Path.Combine(wtDir, "src", "NewFile.cs"), "public class NewFile {}");
            var worker = new SwarmWorkerResult
            {
                RoleName = "Impl",
                WorktreePath = wtDir,
                UsedIsolatedWorktree = true,
                FileDiffs =
                [
                    new FileDiffRecord { RelativePath = "src/NewFile.cs" },
                    new FileDiffRecord { RelativePath = "../escape.txt", AfterContent = "bad" },
                    new FileDiffRecord { RelativePath = ".git/config", AfterContent = "bad" },
                    new FileDiffRecord { RelativePath = "inline.txt", AfterContent = "from-memory" }
                ]
            };

            var (applied, errors) = ParallelSwarmService.ApplyWorkerChangesToWorkspace(mainDir, worker);

            Assert.Equal(2, applied);
            Assert.Equal(2, errors.Count);
            Assert.Equal("public class NewFile {}", File.ReadAllText(Path.Combine(mainDir, "src", "NewFile.cs")));
            Assert.Equal("from-memory", File.ReadAllText(Path.Combine(mainDir, "inline.txt")));
            Assert.False(File.Exists(Path.Combine(tempRoot, "escape.txt")));
            Assert.False(File.Exists(Path.Combine(mainDir, ".git", "config")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GitService_CreateAndRemoveSwarmWorktree_WorksAndProtectsMainRepo()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"kryon-swarm-git-{Guid.NewGuid():N}");
        var repoDir = Path.Combine(tempRoot, "repo");
        Directory.CreateDirectory(repoDir);
        try
        {
            await RunGitAsync(repoDir, "init");
            await RunGitAsync(repoDir, "config user.email test@kryondesk.local");
            await RunGitAsync(repoDir, "config user.name Test User");
            await File.WriteAllTextAsync(Path.Combine(repoDir, "README.md"), "hello\n");
            await RunGitAsync(repoDir, "add README.md");
            await RunGitAsync(repoDir, "commit -m init");

            var git = new GitService();
            var selfRemove = await git.RemoveWorktreeAsync(repoDir, repoDir, "main");
            Assert.False(selfRemove.Success);

            var branchName = ParallelSwarmService.BuildSwarmBranchName("Unit Test", "t1", 1);
            var created = await git.CreateWorktreeAsync(repoDir, branchName);
            Assert.True(created.Success, created.Message);
            Assert.True(Directory.Exists(created.WorktreePath));

            var removed = await git.RemoveWorktreeAsync(repoDir, created.WorktreePath, created.BranchName);
            Assert.True(removed.Success, removed.Message);
            Assert.False(Directory.Exists(created.WorktreePath));

            var branches = await git.GetBranchesAsync(repoDir);
            Assert.DoesNotContain(branchName, branches);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                TryDeleteDirectoryForce(tempRoot);
            }
        }
    }

    private static async Task RunGitAsync(string cwd, string args)
    {
        using var proc = Process.Start(new ProcessStartInfo("git", args)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        await proc.WaitForExitAsync();
        Assert.Equal(0, proc.ExitCode);
    }

    private static void TryDeleteDirectoryForce(string path)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
