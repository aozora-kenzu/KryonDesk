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
    string Error);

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
                if (IsBinaryDiff(diff))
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

        if (revertWorkspaceFiles)
        {
            var earliestDiffs = CollectEarliestFileStatesFrom(conversation.Messages, targetUserMessageIndex);
            var hasValidRoot = !string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot);

            foreach (var diff in earliestDiffs.Values)
            {
                if (IsBinaryDiff(diff))
                {
                    skippedBinary++;
                    continue;
                }

                if (!hasValidRoot)
                {
                    failedFiles.Add($"{diff.RelativePath} (workspace folder unavailable)");
                    continue;
                }

                if (!WorkspaceTools.TryResolveWithinWorkspace(workspaceRoot!, diff.RelativePath, out var fullPath, out var pathErr))
                {
                    failedFiles.Add($"{diff.RelativePath} ({pathErr})");
                    continue;
                }

                try
                {
                    if (diff.IsNewFile)
                    {
                        if (File.Exists(fullPath))
                        {
                            File.Delete(fullPath);
                            deletedFiles++;
                        }
                    }
                    else
                    {
                        var dir = Path.GetDirectoryName(fullPath);
                        if (!string.IsNullOrWhiteSpace(dir))
                        {
                            Directory.CreateDirectory(dir);
                        }
                        File.WriteAllText(fullPath, diff.BeforeContent ?? string.Empty, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                        restoredFiles++;
                    }
                }
                catch (Exception ex)
                {
                    failedFiles.Add($"{diff.RelativePath} ({ex.Message})");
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
            Error: string.Empty);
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
