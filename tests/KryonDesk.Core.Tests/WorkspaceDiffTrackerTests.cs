using System.Diagnostics;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Models;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class WorkspaceDiffTrackerTests : IDisposable
{
    private readonly string _tempDir;

    public WorkspaceDiffTrackerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kryondesk-diff-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task NonGitFolder_TracksCreatedModifiedAndDeletedFiles()
    {
        var keepPath = Path.Combine(_tempDir, "app.cs");
        var delPath = Path.Combine(_tempDir, "old.txt");
        File.WriteAllText(keepPath, "line1\nline2\n");
        File.WriteAllText(delPath, "remove-me\n");

        var snapshot = await WorkspaceDiffTracker.CaptureSnapshotAsync(_tempDir);
        Assert.NotNull(snapshot);
        Assert.False(snapshot.IsGitRepo);

        // Modifikasi, tambah file baru, dan hapus file lama
        File.WriteAllText(keepPath, "line1\nline2-updated\nline3\n");
        File.SetLastWriteTimeUtc(keepPath, DateTime.UtcNow.AddSeconds(2));
        File.WriteAllText(Path.Combine(_tempDir, "new.md"), "# Title\nHello\n");
        File.Delete(delPath);

        var diffs = await WorkspaceDiffTracker.ComputeDiffsAsync(snapshot);
        Assert.Equal(3, diffs.Count);

        var appDiff = Assert.Single(diffs, d => d.RelativePath == "app.cs");
        Assert.Equal(2, appDiff.AddedLines);
        Assert.Equal(1, appDiff.RemovedLines);
        Assert.Contains("+line2-updated", appDiff.UnifiedDiff);

        var newDiff = Assert.Single(diffs, d => d.RelativePath == "new.md");
        Assert.True(newDiff.IsNewFile);
        Assert.True(newDiff.AddedLines >= 2);
        Assert.Equal(0, newDiff.RemovedLines);

        var delDiff = Assert.Single(diffs, d => d.RelativePath == "old.txt");
        Assert.True(delDiff.RemovedLines >= 1);
        Assert.Equal(0, delDiff.AddedLines);
    }

    [Fact]
    public async Task SkipsIgnoredDirectories()
    {
        var binDir = Path.Combine(_tempDir, "bin");
        var objDir = Path.Combine(_tempDir, "obj");
        var nmDir = Path.Combine(_tempDir, "node_modules");
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(objDir);
        Directory.CreateDirectory(nmDir);

        var snapshot = await WorkspaceDiffTracker.CaptureSnapshotAsync(_tempDir);
        Assert.NotNull(snapshot);

        File.WriteAllText(Path.Combine(binDir, "app.dll"), "ignored");
        File.WriteAllText(Path.Combine(objDir, "cache.txt"), "ignored");
        File.WriteAllText(Path.Combine(nmDir, "pkg.js"), "ignored");
        File.WriteAllText(Path.Combine(_tempDir, "real.txt"), "tracked");

        var diffs = await WorkspaceDiffTracker.ComputeDiffsAsync(snapshot);
        var only = Assert.Single(diffs);
        Assert.Equal("real.txt", only.RelativePath);
    }

    [Fact]
    public async Task GitRepo_TracksOnlyTurnChangesEvenForAlreadyDirtyFiles()
    {
        RunGit(_tempDir, "init");
        RunGit(_tempDir, "config user.email test@example.com");
        RunGit(_tempDir, "config user.name TestUser");

        var dirtyPath = Path.Combine(_tempDir, "dirty.txt");
        File.WriteAllText(dirtyPath, "base1\nbase2\n");
        RunGit(_tempDir, "add .");
        RunGit(_tempDir, "commit -m init");

        // Buat file dirty sebelum turn dimulai
        File.WriteAllText(dirtyPath, "base1\ndirty-before-turn\n");

        var snapshot = await WorkspaceDiffTracker.CaptureSnapshotAsync(_tempDir);
        Assert.NotNull(snapshot);
        Assert.True(snapshot.IsGitRepo);

        // Sekarang agent hanya menambah satu baris di atas kondisi dirty
        File.WriteAllText(dirtyPath, "base1\ndirty-before-turn\nadded-in-turn\n");
        File.SetLastWriteTimeUtc(dirtyPath, DateTime.UtcNow.AddSeconds(2));

        var diffs = await WorkspaceDiffTracker.ComputeDiffsAsync(snapshot);
        var single = Assert.Single(diffs);
        Assert.Equal("dirty.txt", single.RelativePath);
        Assert.Equal(1, single.AddedLines);
        Assert.Equal(0, single.RemovedLines);
        Assert.Contains("+added-in-turn", single.UnifiedDiff);
        Assert.DoesNotContain("-base2", single.UnifiedDiff);
    }

    [Fact]
    public async Task GitRepo_TracksTurnChangesEvenWhenCommittedDuringTurn()
    {
        RunGit(_tempDir, "init");
        RunGit(_tempDir, "config user.email test@example.com");
        RunGit(_tempDir, "config user.name TestUser");

        var filePath = Path.Combine(_tempDir, "app.txt");
        File.WriteAllText(filePath, "v0\n");
        RunGit(_tempDir, "add .");
        RunGit(_tempDir, "commit -m initial");

        var snapshot = await WorkspaceDiffTracker.CaptureSnapshotAsync(_tempDir);
        Assert.NotNull(snapshot);
        Assert.False(string.IsNullOrWhiteSpace(snapshot.SnapshotHeadCommit));

        // Ubah file lalu commit di tengah turn sehingga HEAD ikut berpindah
        File.WriteAllText(filePath, "v1\n");
        File.SetLastWriteTimeUtc(filePath, DateTime.UtcNow.AddSeconds(2));
        RunGit(_tempDir, "add .");
        RunGit(_tempDir, "commit -m turn-commit");

        var diffs = await WorkspaceDiffTracker.ComputeDiffsAsync(snapshot);
        var single = Assert.Single(diffs);
        Assert.Equal("app.txt", single.RelativePath);
        Assert.Equal("v0\n", single.BeforeContent);
        Assert.Equal("v1\n", single.AfterContent);
        Assert.False(single.IsNewFile);
    }

    [Fact]
    public async Task NonGitFolder_TracksNewlyCreatedEmptyFile()
    {
        var snapshot = await WorkspaceDiffTracker.CaptureSnapshotAsync(_tempDir);
        Assert.NotNull(snapshot);

        var emptyPath = Path.Combine(_tempDir, "empty.txt");
        File.WriteAllBytes(emptyPath, []);

        var diffs = await WorkspaceDiffTracker.ComputeDiffsAsync(snapshot);
        var single = Assert.Single(diffs);
        Assert.Equal("empty.txt", single.RelativePath);
        Assert.True(single.IsNewFile);
        Assert.Equal(string.Empty, single.BeforeContent);
        Assert.Equal(string.Empty, single.AfterContent);
    }

    [Fact]
    public void UpsertDiff_MergesMultipleEditsToSameFileIntoSingleRecord()
    {
        var list = new List<FileDiffRecord>();
        var first = UnifiedDiffBuilder.Build("src/a.cs", "/tmp/src/a.cs", "line1\nline2", "line1\nline2-v1", isNewFile: false);
        var second = UnifiedDiffBuilder.Build("src/a.cs", "/tmp/src/a.cs", "line1\nline2-v1", "line1\nline2-v2\nline3", isNewFile: false);

        WorkspaceDiffTracker.UpsertDiff(list, first);
        var merged = WorkspaceDiffTracker.UpsertDiff(list, second);

        Assert.Single(list);
        Assert.Equal("src/a.cs", merged.RelativePath);
        Assert.Equal(2, merged.AddedLines);
        Assert.Equal(1, merged.RemovedLines);
        Assert.Contains("-line2", merged.UnifiedDiff);
        Assert.Contains("+line2-v2", merged.UnifiedDiff);
        Assert.Contains("+line3", merged.UnifiedDiff);
    }

    private static void RunGit(string workDir, string args)
    {
        var psi = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit();
        Assert.Equal(0, proc.ExitCode);
    }
}
