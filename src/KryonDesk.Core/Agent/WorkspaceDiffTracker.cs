using System.Text;
using KryonDesk.Core.Git;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Agent;

// Pelacak perubahan file per turn (mendukung repo Git & folder non-Git) beserta agregasi diff per path
public static class WorkspaceDiffTracker
{
    private const int MaxWalkFiles = 6_000;
    private const int MaxChangedFiles = 60;
    private const long MaxNonGitFileCacheBytes = 256 * 1024;
    private const long MaxNonGitTotalCacheBytes = 12 * 1024 * 1024;
    private const long MaxGitDirtyCacheBytes = 2 * 1024 * 1024;

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "bin",
        "obj",
        "node_modules",
        "dist",
        ".vs",
        ".idea",
        "packages",
        "target",
        "__pycache__",
        ".venv",
        ".next",
        ".nuxt"
    };

    public readonly record struct FileStamp(long Length, long LastWriteTicks);

    public sealed class WorkspaceSnapshot
    {
        public required string WorkspaceRoot { get; init; }
        public bool IsGitRepo { get; init; }
        public bool HasGitHead { get; init; }
        public string? SnapshotHeadCommit { get; init; }
        public Dictionary<string, FileStamp> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> CachedBeforeContents { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> DirtyPathsAtSnapshot { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public static async Task<WorkspaceSnapshot?> CaptureSnapshotAsync(string? workspaceRoot, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            return null;
        }

        var fullRoot = Path.GetFullPath(workspaceRoot);
        var isGit = GitService.IsGitRepository(fullRoot);
        var hasGitHead = false;
        string? snapshotHeadCommit = null;
        string? gitTopLevel = null;

        if (isGit)
        {
            var (headCode, headOut, _) = await GitService.RunGitArgsAsync(fullRoot, ["rev-parse", "--verify", "HEAD"], ct, TimeSpan.FromSeconds(5));
            hasGitHead = headCode == 0;
            snapshotHeadCommit = hasGitHead ? headOut.Trim() : null;
            var (topCode, topOut, _) = await GitService.RunGitArgsAsync(fullRoot, ["rev-parse", "--show-toplevel"], ct, TimeSpan.FromSeconds(5));
            var topTrimmed = topOut.TrimEnd('\r', '\n');
            if (topCode == 0 && !string.IsNullOrEmpty(topTrimmed))
            {
                try { gitTopLevel = Path.GetFullPath(topTrimmed); }
                catch { gitTopLevel = null; }
            }
        }

        var snapshot = new WorkspaceSnapshot
        {
            WorkspaceRoot = fullRoot,
            IsGitRepo = isGit,
            HasGitHead = hasGitHead,
            SnapshotHeadCommit = snapshotHeadCommit
        };

        var walked = WalkWorkspaceFiles(fullRoot, MaxWalkFiles);
        long totalCached = 0;
        var shouldCacheAllSmallFiles = !isGit || !hasGitHead;

        foreach (var (relPath, fullPath, stamp) in walked)
        {
            ct.ThrowIfCancellationRequested();
            snapshot.Files[relPath] = stamp;

            if (shouldCacheAllSmallFiles && stamp.Length <= MaxNonGitFileCacheBytes && totalCached + stamp.Length <= MaxNonGitTotalCacheBytes)
            {
                if (TryReadTextFile(fullPath, MaxNonGitFileCacheBytes, out var content))
                {
                    snapshot.CachedBeforeContents[relPath] = content;
                    totalCached += stamp.Length;
                }
            }
        }

        if (isGit && hasGitHead)
        {
            // Simpan isi sebelum turn untuk file dirty, untracked, dan gitignored (mis. .env) agar /rewind tidak kehilangan konten awal
            var (exitCode, stdout, _) = await GitService.RunGitArgsAsync(
                fullRoot,
                ["-c", "core.quotepath=false", "status", "--porcelain=v1", "-z", "-uall", "--ignored=matching", "--", "."],
                ct,
                TimeSpan.FromSeconds(10));
            if (exitCode == 0 && !string.IsNullOrEmpty(stdout))
            {
                var baseDir = gitTopLevel ?? fullRoot;
                var normalizedRootPrefix = Path.TrimEndingDirectorySeparator(fullRoot) + Path.DirectorySeparatorChar;
                foreach (var rawPath in ParsePorcelainZPaths(stdout))
                {
                    if (rawPath.Length == 0 || rawPath.EndsWith('/'))
                    {
                        continue;
                    }

                    string fullPath;
                    try
                    {
                        fullPath = Path.GetFullPath(Path.Combine(baseDir, rawPath.Replace('/', Path.DirectorySeparatorChar)));
                    }
                    catch
                    {
                        continue;
                    }

                    if (!fullPath.StartsWith(normalizedRootPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var relPath = Path.GetRelativePath(fullRoot, fullPath).Replace('\\', '/');
                    if (relPath.Length == 0)
                    {
                        continue;
                    }

                    // Tandai selalu path yang sudah dirty sebelum turn agar tidak pernah fallback ke HEAD bila ukurannya melewati batas cache
                    snapshot.DirtyPathsAtSnapshot.Add(relPath);
                    if (snapshot.CachedBeforeContents.ContainsKey(relPath))
                    {
                        continue;
                    }

                    if (File.Exists(fullPath) && TryReadTextFile(fullPath, MaxGitDirtyCacheBytes, out var dirtyContent))
                    {
                        snapshot.CachedBeforeContents[relPath] = dirtyContent;
                    }
                }
            }
        }

        return snapshot;
    }

    // Parser berbasis delimiter NUL untuk output `git -c core.quotepath=false status --porcelain=v1 -z` tanpa memotong spasi nama file
    internal static IEnumerable<string> ParsePorcelainZPaths(string porcelainOutput)
    {
        if (string.IsNullOrEmpty(porcelainOutput))
        {
            yield break;
        }

        var entries = porcelainOutput.Split('\0');
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Length < 4 || entry[2] != ' ') continue;

            var x = entry[0];
            var y = entry[1];
            var rawPath = entry[3..];

            // Pada format -z, rename/copy (R/C) menempatkan path baru di entry ini dan path lama di entry NUL berikutnya
            if (x is 'R' or 'C' || y is 'R' or 'C')
            {
                i++;
            }

            if (rawPath.Length > 0)
            {
                yield return rawPath;
            }
        }
    }

    public static async Task<List<FileDiffRecord>> ComputeDiffsAsync(WorkspaceSnapshot snapshot, CancellationToken ct = default)
    {
        var results = new List<FileDiffRecord>();
        if (!Directory.Exists(snapshot.WorkspaceRoot))
        {
            return results;
        }

        var currentFiles = new Dictionary<string, (string FullPath, FileStamp Stamp)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relPath, fullPath, stamp) in WalkWorkspaceFiles(snapshot.WorkspaceRoot, MaxWalkFiles))
        {
            currentFiles[relPath] = (fullPath, stamp);
        }

        var candidates = new List<(string RelPath, string FullPath, bool ExistedBefore, bool ExistsNow)>();

        foreach (var (relPath, (fullPath, stamp)) in currentFiles)
        {
            if (!snapshot.Files.TryGetValue(relPath, out var beforeStamp))
            {
                candidates.Add((relPath, fullPath, false, true));
            }
            else if (beforeStamp.Length != stamp.Length || beforeStamp.LastWriteTicks != stamp.LastWriteTicks)
            {
                candidates.Add((relPath, fullPath, true, true));
            }
        }

        foreach (var relPath in snapshot.Files.Keys)
        {
            if (!currentFiles.ContainsKey(relPath))
            {
                var fullPath = Path.Combine(snapshot.WorkspaceRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
                candidates.Add((relPath, fullPath, true, false));
            }
        }

        foreach (var item in candidates.OrderBy(c => c.RelPath, StringComparer.OrdinalIgnoreCase).Take(MaxChangedFiles))
        {
            ct.ThrowIfCancellationRequested();

            var isBinary = false;
            var after = string.Empty;
            if (item.ExistsNow)
            {
                if (IsLikelyBinaryFile(item.FullPath))
                {
                    isBinary = true;
                }
                else
                {
                    TryReadTextFile(item.FullPath, MaxGitDirtyCacheBytes * 2, out after);
                }
            }

            if (isBinary)
            {
                results.Add(new FileDiffRecord
                {
                    RelativePath = item.RelPath,
                    FullPath = item.FullPath,
                    UnifiedDiff = "--- binary file changed ---",
                    AddedLines = 0,
                    RemovedLines = 0,
                    IsNewFile = !item.ExistedBefore
                });
                continue;
            }

            var before = string.Empty;
            if (item.ExistedBefore)
            {
                if (snapshot.CachedBeforeContents.TryGetValue(item.RelPath, out var cached))
                {
                    before = cached;
                }
                else if (snapshot.DirtyPathsAtSnapshot.Contains(item.RelPath))
                {
                    // File sudah dirty sebelum turn namun terlalu besar untuk di-cache: jangan pernah fallback ke HEAD
                    continue;
                }
                else if (snapshot.IsGitRepo && snapshot.HasGitHead)
                {
                    // Gunakan SnapshotHeadCommit (fallback HEAD) agar akurat meski turn melakukan git commit di tengah jalan
                    var gitRef = !string.IsNullOrWhiteSpace(snapshot.SnapshotHeadCommit)
                        ? snapshot.SnapshotHeadCommit
                        : "HEAD";
                    var (code, gitBefore, _) = await GitService.RunGitArgsAsync(
                        snapshot.WorkspaceRoot,
                        ["show", $"{gitRef}:./{item.RelPath}"],
                        ct,
                        TimeSpan.FromSeconds(10));
                    if (code != 0)
                    {
                        // Jangan pernah menyimpan BeforeContent="" untuk file yang sebelumnya ada (mencegah /rewind menimpa file jadi 0 byte)
                        continue;
                    }
                    if (!item.ExistsNow && gitBefore.Contains('\0'))
                    {
                        results.Add(new FileDiffRecord
                        {
                            RelativePath = item.RelPath,
                            FullPath = item.FullPath,
                            UnifiedDiff = "--- binary file changed ---",
                            AddedLines = 0,
                            RemovedLines = 0,
                            IsNewFile = false
                        });
                        continue;
                    }
                    before = gitBefore;
                }
                else
                {
                    // File yang terlalu besar untuk di-cache atau repo tanpa HEAD dilewati agar tidak menghasilkan diff palsu
                    continue;
                }
            }

            if (item.ExistedBefore && item.ExistsNow && string.Equals(before, after, StringComparison.Ordinal))
            {
                continue;
            }

            var diff = UnifiedDiffBuilder.Build(item.RelPath, item.FullPath, before, after, isNewFile: !item.ExistedBefore);
            results.Add(diff);
        }

        return results;
    }

    // Menggabungkan perubahan berulang pada file yang sama agar daftar perubahan tidak duplikat
    public static FileDiffRecord UpsertDiff(List<FileDiffRecord> target, FileDiffRecord incoming)
    {
        var normalized = incoming.RelativePath.Replace('\\', '/');
        incoming.RelativePath = normalized;

        var existingIdx = target.FindIndex(d => d.RelativePath.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        if (existingIdx < 0)
        {
            target.Add(incoming);
            return incoming;
        }

        var existing = target[existingIdx];
        // Jaga catatan file biner agar tidak tertimpa diff teks kosong saat digabung ulang
        if (string.Equals(existing.UnifiedDiff, "--- binary file changed ---", StringComparison.Ordinal) ||
            string.Equals(incoming.UnifiedDiff, "--- binary file changed ---", StringComparison.Ordinal))
        {
            incoming.IsNewFile = existing.IsNewFile;
            target[existingIdx] = incoming;
            return incoming;
        }

        // Selalu pertahankan BeforeContent asli dari catatan pertama (termasuk "" untuk file lama berukuran 0 byte)
        var merged = UnifiedDiffBuilder.Build(
            normalized,
            string.IsNullOrWhiteSpace(incoming.FullPath) ? existing.FullPath : incoming.FullPath,
            existing.BeforeContent,
            incoming.AfterContent,
            existing.IsNewFile);
        target[existingIdx] = merged;
        return merged;
    }

    private static List<(string RelPath, string FullPath, FileStamp Stamp)> WalkWorkspaceFiles(string root, int maxFiles)
    {
        var list = new List<(string, string, FileStamp)>();
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0 && list.Count < maxFiles)
        {
            var dir = stack.Pop();
            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(dir); }
            catch { continue; }

            foreach (var sub in subDirs)
            {
                var name = Path.GetFileName(sub);
                if (IgnoredDirectories.Contains(name))
                {
                    continue;
                }

                // Lewati symlink/junction direktori agar tidak terjadi loop siklik atau keluar dari workspace
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch
                {
                    continue;
                }

                stack.Push(sub);
            }

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { continue; }

            foreach (var file in files)
            {
                if (list.Count >= maxFiles) break;
                try
                {
                    var fi = new FileInfo(file);
                    // Lewati file symlink/reparse point untuk menghindari escape workspace
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                    list.Add((rel, file, new FileStamp(fi.Length, fi.LastWriteTimeUtc.Ticks)));
                }
                catch
                {
                }
            }
        }

        return list;
    }

    private static bool IsLikelyBinaryFile(string fullPath)
    {
        try
        {
            using var fs = File.OpenRead(fullPath);
            var buffer = new byte[Math.Min(4096, (int)Math.Min(fs.Length, 4096))];
            var read = fs.Read(buffer, 0, buffer.Length);
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] == 0) return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadTextFile(string fullPath, long maxBytes, out string content)
    {
        content = string.Empty;
        try
        {
            var fi = new FileInfo(fullPath);
            if (!fi.Exists || fi.Length > maxBytes)
            {
                return false;
            }

            if (IsLikelyBinaryFile(fullPath))
            {
                return false;
            }

            content = File.ReadAllText(fullPath, Encoding.UTF8);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
