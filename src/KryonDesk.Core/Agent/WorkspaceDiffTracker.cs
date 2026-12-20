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
    private const long MaxGitDirtyCacheBytes = 512 * 1024;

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
        public Dictionary<string, FileStamp> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> CachedBeforeContents { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public static async Task<WorkspaceSnapshot?> CaptureSnapshotAsync(string? workspaceRoot, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            return null;
        }

        var fullRoot = Path.GetFullPath(workspaceRoot);
        var isGit = GitService.IsGitRepository(fullRoot);
        var snapshot = new WorkspaceSnapshot
        {
            WorkspaceRoot = fullRoot,
            IsGitRepo = isGit
        };

        var walked = WalkWorkspaceFiles(fullRoot, MaxWalkFiles);
        long totalCached = 0;

        foreach (var (relPath, fullPath, stamp) in walked)
        {
            ct.ThrowIfCancellationRequested();
            snapshot.Files[relPath] = stamp;

            if (!isGit && stamp.Length <= MaxNonGitFileCacheBytes && totalCached + stamp.Length <= MaxNonGitTotalCacheBytes)
            {
                if (TryReadTextFile(fullPath, MaxNonGitFileCacheBytes, out var content))
                {
                    snapshot.CachedBeforeContents[relPath] = content;
                    totalCached += stamp.Length;
                }
            }
        }

        if (isGit)
        {
            // Simpan isi sebelum turn untuk file yang sudah dirty/untracked agar diff tetap turn-scoped
            var (exitCode, stdout, _) = await GitService.RunGitAsync(fullRoot, "status --porcelain -uall", ct, TimeSpan.FromSeconds(10));
            if (exitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
            {
                foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.Length < 4) continue;
                    var rawPath = line[3..].Trim();
                    var arrowIdx = rawPath.IndexOf(" -> ", StringComparison.Ordinal);
                    if (arrowIdx >= 0)
                    {
                        rawPath = rawPath[(arrowIdx + 4)..].Trim();
                    }
                    rawPath = rawPath.Trim('"').Replace('\\', '/');
                    if (string.IsNullOrWhiteSpace(rawPath) || snapshot.CachedBeforeContents.ContainsKey(rawPath))
                    {
                        continue;
                    }

                    var fullPath = Path.Combine(fullRoot, rawPath.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(fullPath) && TryReadTextFile(fullPath, MaxGitDirtyCacheBytes, out var dirtyContent))
                    {
                        snapshot.CachedBeforeContents[rawPath] = dirtyContent;
                    }
                }
            }
        }

        return snapshot;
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
                else if (snapshot.IsGitRepo)
                {
                    var (code, gitBefore, _) = await GitService.RunGitAsync(
                        snapshot.WorkspaceRoot,
                        $"show \"HEAD:{item.RelPath}\"",
                        ct,
                        TimeSpan.FromSeconds(10));
                    if (code == 0)
                    {
                        before = gitBefore;
                    }
                }
                else
                {
                    // File non-Git yang terlalu besar untuk di-cache dilewati agar tidak menghasilkan diff palsu
                    continue;
                }
            }

            if (string.Equals(before, after, StringComparison.Ordinal))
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
        if (!string.IsNullOrEmpty(existing.BeforeContent) || existing.IsNewFile)
        {
            var merged = UnifiedDiffBuilder.Build(
                normalized,
                string.IsNullOrWhiteSpace(incoming.FullPath) ? existing.FullPath : incoming.FullPath,
                existing.BeforeContent,
                incoming.AfterContent,
                existing.IsNewFile);
            target[existingIdx] = merged;
            return merged;
        }

        target[existingIdx] = incoming;
        return incoming;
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
                if (!IgnoredDirectories.Contains(name))
                {
                    stack.Push(sub);
                }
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
