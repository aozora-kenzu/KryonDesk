using System.Text;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Agent;

public sealed record RewindCheckpoint(
    int MessageIndex,
    int TurnNumber,
    string MessageId,
    string PromptPreview,
    string OriginalPrompt,
    List<ContextAttachment> Attachments,
    DateTimeOffset Timestamp,
    int MessagesToRemove,
    int RevertibleFileCount,
    int BinaryFileCount,
    List<string> AffectedFiles);

public sealed record RewindResult(
    bool Success,
    string RestoredPrompt,
    List<ContextAttachment> RestoredAttachments,
    int RemovedMessageCount,
    int RestoredFilesCount,
    int DeletedFilesCount,
    int SkippedBinaryCount,
    List<string> FailedFiles,
    string Error)
{
    public List<string> RestoredFilePaths { get; init; } = [];
    public List<string> DeletedFilePaths { get; init; } = [];
}

public sealed record SingleFileRevertResult(
    bool Success,
    bool DeletedFile,
    bool RestoredFile,
    bool SkippedBinary,
    string ResolvedFullPath,
    string Message);

// Mesin /rewind & /undo percakapan untuk seluruh provider: mengembalikan riwayat ke sebelum pesan user pilihan serta (opsional) memulihkan file workspace lokal
public static class ConversationRewindHelper
{
    private const string BinaryDiffSentinel = "--- binary file changed ---";

    public static List<RewindCheckpoint> BuildCheckpoints(ConversationRecord? conversation)
    {
        var result = new List<RewindCheckpoint>();
        if (conversation is null || conversation.Messages.Count == 0)
        {
            return result;
        }

        var turnNumber = 0;
        for (var i = 0; i < conversation.Messages.Count; i++)
        {
            var msg = conversation.Messages[i];
            if (!string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            turnNumber++;
            var earliestDiffs = CollectEarliestFileStatesFrom(conversation.Messages, i);
            var revertible = 0;
            var binary = 0;
            var affected = new List<string>(earliestDiffs.Count);
            foreach (var diff in earliestDiffs.Values)
            {
                affected.Add(diff.RelativePath);
                // File biner baru tetap bisa dihapus saat rewind; hanya file biner lama yang dimodifikasi yang tidak bisa di-rollback
                if (IsBinaryDiff(diff) && !diff.IsNewFile)
                {
                    binary++;
                }
                else
                {
                    revertible++;
                }
            }

            var preview = BuildPromptPreview(msg.Content, msg.Attachments);
            result.Add(new RewindCheckpoint(
                MessageIndex: i,
                TurnNumber: turnNumber,
                MessageId: msg.Id,
                PromptPreview: preview,
                OriginalPrompt: msg.Content ?? string.Empty,
                Attachments: [.. msg.Attachments],
                Timestamp: msg.Timestamp,
                MessagesToRemove: conversation.Messages.Count - i,
                RevertibleFileCount: revertible,
                BinaryFileCount: binary,
                AffectedFiles: affected));
        }

        // Urutkan turn terbaru di paling atas
        result.Reverse();
        return result;
    }

    public static RewindResult Rewind(
        ConversationRecord? conversation,
        int targetUserMessageIndex,
        bool revertWorkspaceFiles,
        string? workspaceRoot)
    {
        if (conversation is null || conversation.Messages.Count == 0)
        {
            return Failed("No messages available to rewind.");
        }

        if (targetUserMessageIndex < 0 || targetUserMessageIndex >= conversation.Messages.Count)
        {
            return Failed("Selected rewind checkpoint is out of range.");
        }

        var targetMsg = conversation.Messages[targetUserMessageIndex];
        if (!string.Equals(targetMsg.Role, "user", StringComparison.OrdinalIgnoreCase))
        {
            return Failed("Rewind target must be a user message.");
        }

        var restoredFiles = 0;
        var deletedFiles = 0;
        var skippedBinary = 0;
        var failedFiles = new List<string>();
        var restoredPaths = new List<string>();
        var deletedPaths = new List<string>();

        if (revertWorkspaceFiles)
        {
            var earliestDiffs = CollectEarliestFileStatesFrom(conversation.Messages, targetUserMessageIndex);

            foreach (var diff in earliestDiffs.Values)
            {
                var single = RevertSingleDiff(diff, workspaceRoot);
                if (single.SkippedBinary)
                {
                    skippedBinary++;
                    continue;
                }

                if (!single.Success)
                {
                    failedFiles.Add($"{diff.RelativePath} ({single.Message})");
                    continue;
                }

                if (single.DeletedFile)
                {
                    deletedFiles++;
                    if (!string.IsNullOrWhiteSpace(single.ResolvedFullPath))
                    {
                        deletedPaths.Add(single.ResolvedFullPath);
                    }
                }
                else if (single.RestoredFile)
                {
                    restoredFiles++;
                    if (!string.IsNullOrWhiteSpace(single.ResolvedFullPath))
                    {
                        restoredPaths.Add(single.ResolvedFullPath);
                    }
                }
            }
        }

        var restoredPrompt = targetMsg.Content ?? string.Empty;
        var restoredAttachments = targetMsg.Attachments.Select(CloneAttachment).ToList();
        var removedCount = conversation.Messages.Count - targetUserMessageIndex;
        conversation.Messages.RemoveRange(targetUserMessageIndex, removedCount);

        return new RewindResult(
            Success: true,
            RestoredPrompt: restoredPrompt,
            RestoredAttachments: restoredAttachments,
            RemovedMessageCount: removedCount,
            RestoredFilesCount: restoredFiles,
            DeletedFilesCount: deletedFiles,
            SkippedBinaryCount: skippedBinary,
            FailedFiles: failedFiles,
            Error: string.Empty)
        {
            RestoredFilePaths = restoredPaths,
            DeletedFilePaths = deletedPaths
        };
    }

    // Rollback satu FileDiffRecord secara aman (mendukung penghapusan file baru teks/biner + cleanup folder kosong, serta pemulihan atomik file lama)
    public static SingleFileRevertResult RevertSingleDiff(FileDiffRecord diff, string? workspaceRoot)
    {
        if (IsBinaryDiff(diff) && !diff.IsNewFile)
        {
            return new SingleFileRevertResult(false, false, false, true, string.Empty, "binary file cannot be reverted without Git");
        }

        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            return new SingleFileRevertResult(false, false, false, false, string.Empty, "workspace folder unavailable");
        }

        if (!WorkspaceTools.TryResolveWithinWorkspace(workspaceRoot, diff.RelativePath, out var fullPath, out var pathErr))
        {
            return new SingleFileRevertResult(false, false, false, false, string.Empty, pathErr);
        }

        try
        {
            if (diff.IsNewFile)
            {
                var deleted = false;
                if (File.Exists(fullPath))
                {
                    ClearReadOnlyAttribute(fullPath);
                    File.Delete(fullPath);
                    deleted = true;
                }

                PruneEmptyParentDirectories(fullPath, workspaceRoot);
                return new SingleFileRevertResult(true, deleted, false, false, fullPath, deleted ? $"Removed {diff.RelativePath}" : $"{diff.RelativePath} was already removed");
            }
            else
            {
                var dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var emitBom = false;
                if (File.Exists(fullPath))
                {
                    emitBom = FileHasUtf8Bom(fullPath);
                    ClearReadOnlyAttribute(fullPath);
                }

                var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: emitBom);
                var tmpPath = fullPath + ".kryon-rewind.tmp";
                try
                {
                    File.WriteAllText(tmpPath, diff.BeforeContent ?? string.Empty, encoding);
                    File.Move(tmpPath, fullPath, overwrite: true);
                }
                catch
                {
                    try
                    {
                        if (File.Exists(tmpPath)) File.Delete(tmpPath);
                    }
                    catch { }
                    throw;
                }

                return new SingleFileRevertResult(true, false, true, false, fullPath, $"Restored {diff.RelativePath}");
            }
        }
        catch (Exception ex)
        {
            return new SingleFileRevertResult(false, false, false, false, fullPath, ex.Message);
        }
    }

    private static void ClearReadOnlyAttribute(string fullPath)
    {
        try
        {
            var attrs = File.GetAttributes(fullPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(fullPath, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch { }
    }

    private static bool FileHasUtf8Bom(string fullPath)
    {
        try
        {
            using var fs = File.OpenRead(fullPath);
            if (fs.Length < 3) return false;
            Span<byte> bom = stackalloc byte[3];
            var read = fs.Read(bom);
            return read == 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF;
        }
        catch
        {
            return false;
        }
    }

    private static void PruneEmptyParentDirectories(string deletedFilePath, string workspaceRoot)
    {
        try
        {
            var rootNormalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
            var dir = Path.GetDirectoryName(Path.GetFullPath(deletedFilePath));
            while (!string.IsNullOrWhiteSpace(dir))
            {
                var dirNormalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
                if (string.Equals(dirNormalized, rootNormalized, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                if (!dirNormalized.StartsWith(rootNormalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                if (!Directory.Exists(dirNormalized))
                {
                    dir = Path.GetDirectoryName(dirNormalized);
                    continue;
                }
                if (Directory.EnumerateFileSystemEntries(dirNormalized).Any())
                {
                    break;
                }
                Directory.Delete(dirNormalized);
                dir = Path.GetDirectoryName(dirNormalized);
            }
        }
        catch { }
    }

    public static int FindPrecedingUserMessageIndex(ConversationRecord? conversation, string? messageId)
    {
        if (conversation is null || string.IsNullOrWhiteSpace(messageId))
        {
            return -1;
        }

        var idx = conversation.Messages.FindIndex(m => string.Equals(m.Id, messageId, StringComparison.Ordinal));
        if (idx < 0) return -1;

        for (var i = idx; i >= 0; i--)
        {
            if (string.Equals(conversation.Messages[i].Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    // Ambil FileDiffRecord pertama per RelativePath mulai dari targetUserMessageIndex agar rollback multi-turn tepat kembali ke state sebelum turn tersebut
    private static Dictionary<string, FileDiffRecord> CollectEarliestFileStatesFrom(List<ChatMessage> messages, int startIndex)
    {
        var map = new Dictionary<string, FileDiffRecord>(StringComparer.OrdinalIgnoreCase);
        for (var i = startIndex; i < messages.Count; i++)
        {
            var diffs = messages[i].FileDiffs;
            if (diffs is null || diffs.Count == 0) continue;
            foreach (var d in diffs)
            {
                var rel = (d.RelativePath ?? string.Empty).Replace('\\', '/').Trim();
                if (string.IsNullOrWhiteSpace(rel)) continue;
                map.TryAdd(rel, d);
            }
        }
        return map;
    }

    private static bool IsBinaryDiff(FileDiffRecord diff)
        => string.Equals(diff.UnifiedDiff, BinaryDiffSentinel, StringComparison.Ordinal);

    private static string BuildPromptPreview(string? content, List<ContextAttachment> attachments)
    {
        var clean = (content ?? string.Empty)
            .Replace("\r\n", " ")
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Trim();

        while (clean.Contains("  ", StringComparison.Ordinal))
        {
            clean = clean.Replace("  ", " ", StringComparison.Ordinal);
        }

        if (string.IsNullOrWhiteSpace(clean))
        {
            if (attachments.Count > 0)
            {
                var hasMedia = attachments.Any(a => a.Kind == AttachmentKind.Image);
                return hasMedia
                    ? $"(attached media · {attachments.Count})"
                    : $"({attachments.Count} attached {(attachments.Count == 1 ? "item" : "items")})";
            }
            return "(empty prompt)";
        }

        return clean.Length > 92 ? clean[..89].TrimEnd() + "..." : clean;
    }

    private static ContextAttachment CloneAttachment(ContextAttachment a) => new()
    {
        Kind = a.Kind,
        Label = a.Label,
        Path = a.Path,
        ContentPreview = a.ContentPreview,
        MimeType = a.MimeType,
        ImageWidth = a.ImageWidth,
        ImageHeight = a.ImageHeight,
        FileSizeBytes = a.FileSizeBytes
    };

    private static RewindResult Failed(string error)
        => new(false, string.Empty, [], 0, 0, 0, 0, [], error);
}
