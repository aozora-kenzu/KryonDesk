using System.Text;

namespace KryonDesk.Core.Agent;

// Helper pembacaan file lokal aman & berbatas untuk preview di Right Side Panel (tanpa memuat file besar/biner ke RAM)
public static class LocalFilePreviewHelper
{
    public const int MaxPreviewBytes = 1_500_000; // 1.5 MB
    private const int BinaryProbeLength = 8_192;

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
    {
        content = string.Empty;
        statusNote = string.Empty;
        isBinary = false;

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
            var effectiveLen = truncated ? Math.Min(totalRead, limit) : totalRead;

            var hasUtf16LeBom = effectiveLen >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE;
            var hasUtf16BeBom = effectiveLen >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF;
            var hasUtf8Bom = effectiveLen >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF;

            if (!hasUtf16LeBom && !hasUtf16BeBom)
            {
                var probeLen = Math.Min(effectiveLen, BinaryProbeLength);
                for (var i = 0; i < probeLen; i++)
                {
                    if (buffer[i] == 0x00)
                    {
                        isBinary = true;
                        statusNote = $"Binary file ({FormatFileSize(totalBytes)})";
                        return true;
                    }
                }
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

            var lineCount = CountLines(content);
            statusNote = truncated
                ? $"Showing first {FormatFileSize(effectiveLen)} of {FormatFileSize(totalBytes)} (truncated)"
                : $"{lineCount:N0} line{(lineCount == 1 ? "" : "s")} · {FormatFileSize(totalBytes)}";

            return true;
        }
        catch (Exception ex)
        {
            statusNote = $"Unable to read file: {ex.Message}";
            return false;
        }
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
