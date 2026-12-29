using System.Text;

namespace KryonDesk.Core.Agent;

// Helper pembacaan file lokal aman & berbatas untuk preview di Right Side Panel (tanpa memuat file besar/biner ke RAM)
public static class LocalFilePreviewHelper
{
    public const int MaxPreviewBytes = 1_500_000; // 1.5 MB
    public const long MaxImagePreviewBytes = 25L * 1024 * 1024; // 25 MB
    private const int BinaryProbeLength = 8_192;

    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".ico"
    };

    public static bool IsSupportedImageFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        return SupportedImageExtensions.Contains(Path.GetExtension(path));
    }

    public static bool TryReadImageBytes(
        string fullPath,
        out byte[] bytes,
        out string formatLabel,
        out string statusNote,
        long maxBytes = MaxImagePreviewBytes)
    {
        bytes = [];
        formatLabel = string.Empty;
        statusNote = string.Empty;

        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            statusNote = "File not found.";
            return false;
        }

        if (!IsSupportedImageFile(fullPath))
        {
            statusNote = "Unsupported image format.";
            return false;
        }

        var ext = Path.GetExtension(fullPath).TrimStart('.').ToUpperInvariant();
        formatLabel = ext == "JPG" ? "JPEG" : ext;

        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length <= 0)
            {
                statusNote = "Image file is empty (0 B).";
                return false;
            }
            if (fs.Length > maxBytes)
            {
                statusNote = $"Image exceeds preview limit ({FormatFileSize(fs.Length)} > {FormatFileSize(maxBytes)}).";
                return false;
            }

            var buf = new byte[fs.Length];
            var totalRead = 0;
            while (totalRead < buf.Length)
            {
                var read = fs.Read(buf, totalRead, buf.Length - totalRead);
                if (read == 0) break;
                totalRead += read;
            }

            if (totalRead != buf.Length)
            {
                Array.Resize(ref buf, totalRead);
            }

            bytes = buf;
            statusNote = $"{formatLabel} image ({FormatFileSize(bytes.Length)})";
            return true;
        }
        catch (Exception ex)
        {
            statusNote = $"Unable to read image: {ex.Message}";
            return false;
        }
    }

    public static string FormatBreadcrumb(string fullPath, string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return string.Empty;
        }

        string normalizedFull;
        try
        {
            normalizedFull = Path.GetFullPath(fullPath);
        }
        catch
        {
            return Path.GetFileName(fullPath);
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            try
            {
                var rootFull = Path.GetFullPath(workspaceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var prefix = rootFull + Path.DirectorySeparatorChar;
                if (normalizedFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var rootName = Path.GetFileName(rootFull);
                    var relative = normalizedFull[prefix.Length..];
                    var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                    if (!string.IsNullOrEmpty(rootName))
                    {
                        return string.Join(" › ", segments.Prepend(rootName));
                    }
                    return string.Join(" › ", segments);
                }
            }
            catch
            {
                // Jatuh ke format fallback 4 segmen terakhir
            }
        }

        var parts = normalizedFull.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 4)
        {
            return string.Join(" › ", parts);
        }

        return string.Join(" › ", parts.TakeLast(4));
    }

    public static bool TryReadTextPreview(
        string fullPath,
        out string content,
        out string statusNote,
        out bool isBinary,
        int maxBytes = MaxPreviewBytes)
        => TryReadTextPreview(fullPath, out content, out statusNote, out isBinary, out _, maxBytes);

    public static bool TryReadTextPreview(
        string fullPath,
        out string content,
        out string statusNote,
        out bool isBinary,
        out bool isTruncated,
        int maxBytes = MaxPreviewBytes)
    {
        content = string.Empty;
        statusNote = string.Empty;
        isBinary = false;
        isTruncated = false;

        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            statusNote = "File not found.";
            return false;
        }

        try
        {
            var limit = Math.Max(1024, maxBytes);
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var totalBytes = fs.Length;
            var toRead = (int)Math.Min(totalBytes, limit + 1L);
            var buffer = new byte[toRead];
            var totalRead = 0;

            while (totalRead < toRead)
            {
                var read = fs.Read(buffer, totalRead, toRead - totalRead);
                if (read == 0)
                {
                    break;
                }
                totalRead += read;
            }

            var truncated = totalRead > limit || totalBytes > limit;
            isTruncated = truncated;
            var effectiveLen = truncated ? Math.Min(totalRead, limit) : totalRead;

            var hasUtf16LeBom = effectiveLen >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE;
            var hasUtf16BeBom = effectiveLen >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF;
            var hasUtf8Bom = effectiveLen >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF;

            if (!hasUtf16LeBom && !hasUtf16BeBom && IsBinaryBytes(buffer.AsSpan(0, effectiveLen)))
            {
                isBinary = true;
                statusNote = $"Binary file ({FormatFileSize(totalBytes)})";
                return true;
            }

            if (hasUtf16LeBom)
            {
                content = Encoding.Unicode.GetString(buffer, 2, Math.Max(0, effectiveLen - 2));
            }
            else if (hasUtf16BeBom)
            {
                content = Encoding.BigEndianUnicode.GetString(buffer, 2, Math.Max(0, effectiveLen - 2));
            }
            else if (hasUtf8Bom)
            {
                content = Encoding.UTF8.GetString(buffer, 3, Math.Max(0, effectiveLen - 3));
            }
            else
            {
                content = Encoding.UTF8.GetString(buffer, 0, effectiveLen);
            }

            statusNote = FormatPreviewStatus(content, totalBytes, truncated);
            return true;
        }
        catch (Exception ex)
        {
            statusNote = $"Unable to read file: {ex.Message}";
            return false;
        }
    }

    // Simpan perubahan file secara atomik dengan mempertahankan encoding/BOM dan line ending asli
    public static bool TrySaveTextFile(string fullPath, string content, out string statusNote)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            statusNote = "Invalid file path.";
            return false;
        }

        if (Directory.Exists(fullPath))
        {
            statusNote = "Cannot save to a directory path.";
            return false;
        }

        if (!File.Exists(fullPath))
        {
            statusNote = "File no longer exists on disk.";
            return false;
        }

        var safeContent = content ?? string.Empty;
        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.kryontmp";
        try
        {
            var encoding = DetectExistingEncoding(fullPath);
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, encoding))
            {
                writer.Write(safeContent);
            }

            File.Move(tempPath, fullPath, overwrite: true);
            var savedBytes = new FileInfo(fullPath).Length;
            statusNote = FormatPreviewStatus(safeContent, savedBytes, truncated: false);
            return true;
        }
        catch (Exception ex)
        {
            statusNote = $"Unable to save file: {ex.Message}";
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch { }
        }
    }

    private static Encoding DetectExistingEncoding(string fullPath)
    {
        try
        {
            var bom = new byte[3];
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var read = fs.Read(bom, 0, bom.Length);
            if (read >= 2 && bom[0] == 0xFF && bom[1] == 0xFE)
            {
                return Encoding.Unicode;
            }
            if (read >= 2 && bom[0] == 0xFE && bom[1] == 0xFF)
            {
                return Encoding.BigEndianUnicode;
            }
            if (read >= 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF)
            {
                return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            }
        }
        catch { }

        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    }

    public static bool IsBinaryBytes(ReadOnlySpan<byte> bytes)
    {
        var probeLen = Math.Min(bytes.Length, BinaryProbeLength);
        for (var i = 0; i < probeLen; i++)
        {
            if (bytes[i] == 0x00)
            {
                return true;
            }
        }
        return false;
    }

    public static string FormatPreviewStatus(string content, long fileBytes, bool truncated, string? sourceLabel = null)
    {
        var prefix = string.IsNullOrWhiteSpace(sourceLabel) ? string.Empty : $"{sourceLabel.Trim()} · ";
        if (truncated)
        {
            return $"{prefix}Showing first {FormatFileSize(MaxPreviewBytes)} of {FormatFileSize(fileBytes)} (truncated)";
        }

        var lineCount = CountLines(content);
        return $"{prefix}{lineCount:N0} line{(lineCount == 1 ? "" : "s")} · {FormatFileSize(fileBytes)}";
    }

    public static string FormatRemoteBreadcrumb(string remotePath, string? baseRoot, string hostLabel)
    {
        var cleanHost = string.IsNullOrWhiteSpace(hostLabel) ? "SSH" : hostLabel.Trim();
        var cleanPath = (remotePath ?? string.Empty).Replace('\\', '/').Trim();
        if (string.IsNullOrWhiteSpace(cleanPath))
        {
            return cleanHost;
        }

        if (!string.IsNullOrWhiteSpace(baseRoot))
        {
            var cleanBase = baseRoot.Replace('\\', '/').Trim().TrimEnd('/');
            if (!string.IsNullOrEmpty(cleanBase) &&
                cleanPath.StartsWith(cleanBase + "/", StringComparison.Ordinal))
            {
                cleanPath = cleanPath[(cleanBase.Length + 1)..];
            }
        }

        var segments = cleanPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return cleanHost;
        }

        var tail = segments.Length <= 4 ? segments : segments.TakeLast(4);
        return string.Join(" › ", tail.Prepend(cleanHost));
    }

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.##} MB";
    }

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var lines = 1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lines++;
            }
        }
        return lines;
    }
}
