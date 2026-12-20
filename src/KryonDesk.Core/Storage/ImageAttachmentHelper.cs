using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;

namespace KryonDesk.Core.Storage;

// Helper portable untuk menyimpan, me-resolve, dan memuat lampiran gambar di <ExeDir>/data/attachments/
public static class ImageAttachmentHelper
{
    public const long MaxImageBytes = 20L * 1024 * 1024;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png",
        ".jpg",
        ".jpeg",
        ".webp",
        ".gif",
        ".bmp"
    };

    public static bool IsSupportedImageExtension(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var ext = Path.GetExtension(path);
        return SupportedExtensions.Contains(ext);
    }

    public static string GetMimeTypeFromPath(string path)
    {
        var ext = Path.GetExtension(path)?.ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            _ => "image/png"
        };
    }

    public static string GetExtensionForMimeType(string? mimeType)
    {
        var normalized = NormalizeMimeType(mimeType);
        return normalized switch
        {
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            _ => ".png"
        };
    }

    public static string NormalizeMimeType(string? mimeType)
    {
        var raw = (mimeType ?? string.Empty).Trim().ToLowerInvariant();
        return raw switch
        {
            "image/jpg" or "image/jpeg" => "image/jpeg",
            "image/webp" => "image/webp",
            "image/gif" => "image/gif",
            "image/bmp" => "image/bmp",
            _ => "image/png"
        };
    }

    public static string ResolveAttachmentPath(string rawPath, string? dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            var candidate = Path.IsPathRooted(rawPath)
                ? rawPath
                : Path.Combine(dataDirectory, rawPath.Replace('/', Path.DirectorySeparatorChar));

            if (File.Exists(candidate))
            {
                return candidate;
            }

            // Fallback saat folder portable dipindahkan ke direktori baru
            var fileName = Path.GetFileName(rawPath);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                var movedCandidate = Path.Combine(dataDirectory, "attachments", fileName);
                if (File.Exists(movedCandidate))
                {
                    return movedCandidate;
                }
            }

            return candidate;
        }

        return rawPath;
    }

    public static ContextAttachment SaveImageBytes(
        string dataDirectory,
        byte[] imageBytes,
        string mimeType = "image/png",
        string? label = null,
        int width = 0,
        int height = 0)
    {
        if (imageBytes is null || imageBytes.Length == 0)
        {
            throw new ArgumentException("Image data is empty.", nameof(imageBytes));
        }

        if (imageBytes.Length > MaxImageBytes)
        {
            throw new InvalidOperationException($"Image exceeds the {FormatFileSize(MaxImageBytes)} size limit.");
        }

        var normalizedMime = NormalizeMimeType(mimeType);
        var ext = GetExtensionForMimeType(normalizedMime);
        var attachmentsDir = Path.Combine(dataDirectory, "attachments");
        Directory.CreateDirectory(attachmentsDir);

        var fileName = $"img-{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}{ext}";
        var fullPath = Path.Combine(attachmentsDir, fileName);
        File.WriteAllBytes(fullPath, imageBytes);

        return new ContextAttachment
        {
            Kind = AttachmentKind.Image,
            Label = string.IsNullOrWhiteSpace(label) ? $"Screenshot {DateTimeOffset.Now:HH:mm:ss}{ext}" : label.Trim(),
            Path = $"attachments/{fileName}",
            MimeType = normalizedMime,
            ImageWidth = Math.Max(0, width),
            ImageHeight = Math.Max(0, height),
            FileSizeBytes = imageBytes.Length
        };
    }

    public static ContextAttachment ImportImageFile(
        string dataDirectory,
        string sourcePath,
        int width = 0,
        int height = 0)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            throw new FileNotFoundException("Image file was not found.", sourcePath);
        }

        if (!IsSupportedImageExtension(sourcePath))
        {
            throw new NotSupportedException($"Unsupported image format: {Path.GetExtension(sourcePath)}");
        }

        var info = new FileInfo(sourcePath);
        if (info.Length <= 0)
        {
            throw new InvalidOperationException("Image file is empty.");
        }

        if (info.Length > MaxImageBytes)
        {
            throw new InvalidOperationException($"Image exceeds the {FormatFileSize(MaxImageBytes)} size limit.");
        }

        var bytes = File.ReadAllBytes(sourcePath);
        var mimeType = GetMimeTypeFromPath(sourcePath);
        return SaveImageBytes(dataDirectory, bytes, mimeType, Path.GetFileName(sourcePath), width, height);
    }

    public static AiImageContent? TryLoadImageContent(ContextAttachment attachment, string? dataDirectory)
    {
        if (attachment.Kind != AttachmentKind.Image)
        {
            return null;
        }

        var resolvedPath = ResolveAttachmentPath(attachment.Path, dataDirectory);
        if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(resolvedPath);
            if (info.Length <= 0 || info.Length > MaxImageBytes)
            {
                return null;
            }

            var bytes = File.ReadAllBytes(resolvedPath);
            var mime = !string.IsNullOrWhiteSpace(attachment.MimeType)
                ? NormalizeMimeType(attachment.MimeType)
                : GetMimeTypeFromPath(resolvedPath);

            return new AiImageContent
            {
                MimeType = mime,
                Base64Data = Convert.ToBase64String(bytes),
                Label = attachment.Label
            };
        }
        catch
        {
            return null;
        }
    }

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{Math.Max(0, bytes)} B";
        }
        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024.0:0.#} KB";
        }
        return $"{bytes / (1024.0 * 1024.0):0.#} MB";
    }
}
