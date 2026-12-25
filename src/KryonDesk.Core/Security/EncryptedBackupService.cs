using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KryonDesk.Core.Storage;

namespace KryonDesk.Core.Security;

public sealed record BackupExportResult(int FileCount, long ArchiveBytes, int PortableSecretsCount);

public sealed record BackupRestoreResult(int RestoredFileCount, int ReEncryptedSecretsCount, string? SafetyBackupDirectory);

// Layanan backup & restore portable terenkripsi end-to-end (AES-256-GCM + PBKDF2-SHA256)
// Mengonversi secret DPAPI menjadi bentuk portable di dalam arsip terenkripsi lalu mengenkripsi ulang dengan DPAPI mesin tujuan
public static class EncryptedBackupService
{
    public const int FormatVersion = 1;
    public const int DefaultIterations = 600_000;
    public const int MinIterations = 100_000;
    public const int MaxIterations = 5_000_000;
    public const int MinPassphraseLength = 8;
    public const long MaxBackupFileBytes = 200L * 1024 * 1024;
    public const long MaxUncompressedBytes = 256L * 1024 * 1024;

    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int HeaderSize = 4 + 1 + 4 + SaltSize + NonceSize; // 37 bytes
    private const string ManifestEntryName = "backup-manifest.json";
    private const string PortableSecretPrefix = "__kryon_portable_secret__:";

    private static ReadOnlySpan<byte> MagicBytes => "KDBK"u8;

    private static readonly HashSet<string> AllowedRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "settings.json",
        "providers.json",
        "accounts.json",
        "projects.json",
        "ssh-hosts.json",
        "automations.json",
        "plugins.json",
        "connectors.json",
        "usage.json",
        "window-state.json"
    };

    private static readonly HashSet<string> SecretBearingRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "providers.json",
        "accounts.json",
        "connectors.json",
        "plugins.json",
        "automations.json"
    };

    private static readonly HashSet<string> AllowedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "conversations",
        "memory",
        "skills",
        "sounds",
        "attachments"
    };

    public static BackupExportResult CreateBackup(PortablePaths paths, string outputFilePath, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (string.IsNullOrWhiteSpace(outputFilePath))
        {
            throw new ArgumentException("Backup output path is required.", nameof(outputFilePath));
        }
        ValidatePassphrase(passphrase);

        var fileCount = 0;
        var portableSecretsCount = 0;
        byte[]? plainZipBytes = null;
        byte[]? encryptedBytes = null;

        try
        {
            using (var zipStream = new MemoryStream())
            {
                using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    if (Directory.Exists(paths.DataDirectory))
                    {
                        foreach (var rootFile in AllowedRootFiles)
                        {
                            var fullPath = Path.Combine(paths.DataDirectory, rootFile);
                            if (!File.Exists(fullPath) || IsReparsePoint(fullPath))
                            {
                                continue;
                            }

                            byte[] content;
                            if (SecretBearingRootFiles.Contains(rootFile))
                            {
                                var rawText = File.ReadAllText(fullPath, Encoding.UTF8);
                                var converted = ConvertJsonSecrets(rawText, toPortable: true, out var count);
                                portableSecretsCount += count;
                                content = Encoding.UTF8.GetBytes(converted);
                            }
                            else
                            {
                                content = File.ReadAllBytes(fullPath);
                            }

                            WriteZipEntry(archive, rootFile, content);
                            fileCount++;
                        }

                        foreach (var folder in AllowedDirectories)
                        {
                            var dirPath = Path.Combine(paths.DataDirectory, folder);
                            if (!Directory.Exists(dirPath) || IsReparsePoint(dirPath))
                            {
                                continue;
                            }

                            var baseFull = Path.GetFullPath(paths.DataDirectory);
                            foreach (var file in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
                            {
                                var ext = Path.GetExtension(file);
                                if (ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase) ||
                                    ext.Equals(".bak", StringComparison.OrdinalIgnoreCase) ||
                                    IsReparsePoint(file))
                                {
                                    continue;
                                }

                                var rel = Path.GetRelativePath(baseFull, file).Replace('\\', '/');
                                if (!IsAllowedEntryPath(rel))
                                {
                                    continue;
                                }

                                var bytes = File.ReadAllBytes(file);
                                WriteZipEntry(archive, rel, bytes);
                                fileCount++;
                            }
                        }
                    }

                    var manifestJson = JsonSerializer.Serialize(new
                    {
                        formatVersion = FormatVersion,
                        createdUtc = DateTimeOffset.UtcNow.ToString("O"),
                        fileCount
                    });
                    WriteZipEntry(archive, ManifestEntryName, Encoding.UTF8.GetBytes(manifestJson));
                }

                plainZipBytes = zipStream.ToArray();
            }

            encryptedBytes = EncryptPayload(plainZipBytes, passphrase, DefaultIterations);

            var fullOut = Path.GetFullPath(outputFilePath);
            var outDir = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrWhiteSpace(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            var tmpPath = fullOut + ".tmp";
            File.WriteAllBytes(tmpPath, encryptedBytes);
            File.Move(tmpPath, fullOut, overwrite: true);

            return new BackupExportResult(fileCount, encryptedBytes.LongLength, portableSecretsCount);
        }
        finally
        {
            if (plainZipBytes is not null)
            {
                CryptographicOperations.ZeroMemory(plainZipBytes);
            }
        }
    }

    public static BackupRestoreResult RestoreBackup(PortablePaths paths, string backupFilePath, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (string.IsNullOrWhiteSpace(backupFilePath) || !File.Exists(backupFilePath))
        {
            throw new FileNotFoundException("Backup file was not found.", backupFilePath);
        }
        ValidatePassphrase(passphrase);

        var info = new FileInfo(backupFilePath);
        if (info.Length is < (HeaderSize + TagSize) or > MaxBackupFileBytes)
        {
            throw new CryptographicException("Backup file size is invalid or exceeds supported limits.");
        }

        var encrypted = File.ReadAllBytes(backupFilePath);
        byte[]? plainZipBytes = null;

        try
        {
            plainZipBytes = DecryptPayload(encrypted, passphrase);

            using var zipStream = new MemoryStream(plainZipBytes, writable: false);
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: false);

            // Validasi menyeluruh terhadap seluruh entry sebelum menulis satu file pun ke data/
            var validEntries = new List<(ZipArchiveEntry Entry, string NormalizedPath)>();
            long totalUncompressed = 0;

            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                var rawName = entry.FullName;
                if (rawName.Contains('\\', StringComparison.Ordinal) || rawName.Any(char.IsControl))
                {
                    throw new InvalidDataException($"Backup archive contains unsafe entry path '{rawName}'.");
                }

                var normalized = rawName.TrimStart();
                if (normalized.Equals(ManifestEntryName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!IsAllowedEntryPath(normalized))
                {
                    throw new InvalidDataException($"Backup archive contains disallowed or unsafe entry '{rawName}'.");
                }

                totalUncompressed += Math.Max(0, entry.Length);
                if (totalUncompressed > MaxUncompressedBytes)
                {
                    throw new InvalidDataException("Backup archive exceeds maximum safe uncompressed size.");
                }

                validEntries.Add((entry, normalized));
            }

            paths.EnsureDirectories();

            // Simpan snapshot keamanan otomatis atas file konfigurasi utama saat ini sebelum ditimpa
            string? safetyDir = null;
            var existingConfigs = AllowedRootFiles
                .Select(f => (Name: f, Full: Path.Combine(paths.DataDirectory, f)))
                .Where(x => File.Exists(x.Full))
                .ToList();
            if (existingConfigs.Count > 0)
            {
                safetyDir = Path.Combine(paths.DataDirectory, "backups", $"pre-restore-{DateTime.Now:yyyyMMdd-HHmmss}");
                Directory.CreateDirectory(safetyDir);
                foreach (var (name, full) in existingConfigs)
                {
                    File.Copy(full, Path.Combine(safetyDir, name), overwrite: true);
                }
            }

            var dataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.DataDirectory));
            var dataRootPrefix = dataRoot + Path.DirectorySeparatorChar;
            var restoredCount = 0;
            var reEncryptedSecrets = 0;

            foreach (var (entry, normalized) in validEntries)
            {
                var targetPath = Path.GetFullPath(Path.Combine(dataRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
                if (!targetPath.StartsWith(dataRootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Resolved restore path escapes data directory: '{normalized}'.");
                }

                var targetDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrWhiteSpace(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }

                using var entryStream = entry.Open();
                using var buffer = new MemoryStream();
                entryStream.CopyTo(buffer);
                var entryBytes = buffer.ToArray();

                try
                {
                    var tmpPath = targetPath + ".tmp";
                    if (SecretBearingRootFiles.Contains(normalized))
                    {
                        var text = Encoding.UTF8.GetString(entryBytes);
                        var reEncryptedJson = ConvertJsonSecrets(text, toPortable: false, out var count);
                        reEncryptedSecrets += count;
                        File.WriteAllText(tmpPath, reEncryptedJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    }
                    else
                    {
                        File.WriteAllBytes(tmpPath, entryBytes);
                    }
                    File.Move(tmpPath, targetPath, overwrite: true);
                    restoredCount++;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(entryBytes);
                }
            }

            return new BackupRestoreResult(restoredCount, reEncryptedSecrets, safetyDir);
        }
        finally
        {
            if (plainZipBytes is not null)
            {
                CryptographicOperations.ZeroMemory(plainZipBytes);
            }
        }
    }

    internal static byte[] EncryptArchiveBytesForTest(byte[] zipBytes, string passphrase)
        => EncryptPayload(zipBytes, passphrase, MinIterations);

    private static byte[] EncryptPayload(byte[] plainBytes, string passphrase, int iterations)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var passphraseBytes = Encoding.UTF8.GetBytes(passphrase);
        byte[]? key = null;

        try
        {
            key = Rfc2898DeriveBytes.Pbkdf2(passphraseBytes, salt, iterations, HashAlgorithmName.SHA256, KeySize);
            var output = new byte[HeaderSize + plainBytes.Length + TagSize];
            var span = output.AsSpan();

            MagicBytes.CopyTo(span[..4]);
            span[4] = FormatVersion;
            BinaryPrimitives.WriteInt32BigEndian(span.Slice(5, 4), iterations);
            salt.CopyTo(span.Slice(9, SaltSize));
            nonce.CopyTo(span.Slice(9 + SaltSize, NonceSize));

            var header = span[..HeaderSize];
            var ciphertext = span.Slice(HeaderSize, plainBytes.Length);
            var tag = span.Slice(HeaderSize + plainBytes.Length, TagSize);

            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plainBytes, ciphertext, tag, header);
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passphraseBytes);
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
    }

    private static byte[] DecryptPayload(byte[] encryptedBytes, string passphrase)
    {
        if (encryptedBytes.Length < HeaderSize + TagSize)
        {
            throw new CryptographicException("Invalid passphrase or corrupted backup file.");
        }

        var span = encryptedBytes.AsSpan();
        if (!span[..4].SequenceEqual(MagicBytes) || span[4] != FormatVersion)
        {
            throw new CryptographicException("Unsupported or corrupted KryonDesk backup file.");
        }

        var iterations = BinaryPrimitives.ReadInt32BigEndian(span.Slice(5, 4));
        if (iterations is < MinIterations or > MaxIterations)
        {
            throw new CryptographicException("Corrupted backup header (invalid KDF iterations).");
        }

        var header = span[..HeaderSize];
        var salt = span.Slice(9, SaltSize);
        var nonce = span.Slice(9 + SaltSize, NonceSize);
        var cipherLen = encryptedBytes.Length - HeaderSize - TagSize;
        var ciphertext = span.Slice(HeaderSize, cipherLen);
        var tag = span.Slice(HeaderSize + cipherLen, TagSize);

        var passphraseBytes = Encoding.UTF8.GetBytes(passphrase);
        byte[]? key = null;
        byte[] plainBytes = new byte[cipherLen];

        try
        {
            key = Rfc2898DeriveBytes.Pbkdf2(passphraseBytes, salt, iterations, HashAlgorithmName.SHA256, KeySize);
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plainBytes, header);
            return plainBytes;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plainBytes);
            throw new CryptographicException("Invalid passphrase or corrupted backup file.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passphraseBytes);
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
    }

    private static string ConvertJsonSecrets(string jsonText, bool toPortable, out int convertedCount)
    {
        convertedCount = 0;
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            return jsonText;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(jsonText);
        }
        catch (JsonException)
        {
            return jsonText;
        }

        if (root is null)
        {
            return jsonText;
        }

        var localCount = 0;
        WalkAndConvert(root, toPortable, ref localCount);
        convertedCount = localCount;
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static void WalkAndConvert(JsonNode node, bool toPortable, ref int count)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(kv => kv.Key).ToList())
                {
                    var child = obj[key];
                    if (child is JsonValue val && val.TryGetValue<string>(out var str) && !string.IsNullOrEmpty(str))
                    {
                        if (toPortable && str.StartsWith(DpapiSecretStore.Prefix, StringComparison.Ordinal))
                        {
                            if (DpapiSecretStore.TryDecrypt(str, out var plain))
                            {
                                obj[key] = PortableSecretPrefix + plain;
                                count++;
                            }
                        }
                        else if (!toPortable && str.StartsWith(PortableSecretPrefix, StringComparison.Ordinal))
                        {
                            var plain = str[PortableSecretPrefix.Length..];
                            obj[key] = DpapiSecretStore.Encrypt(plain);
                            count++;
                        }
                    }
                    else if (child is not null)
                    {
                        WalkAndConvert(child, toPortable, ref count);
                    }
                }
                break;

            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    var child = arr[i];
                    if (child is JsonValue val && val.TryGetValue<string>(out var str) && !string.IsNullOrEmpty(str))
                    {
                        if (toPortable && str.StartsWith(DpapiSecretStore.Prefix, StringComparison.Ordinal))
                        {
                            if (DpapiSecretStore.TryDecrypt(str, out var plain))
                            {
                                arr[i] = PortableSecretPrefix + plain;
                                count++;
                            }
                        }
                        else if (!toPortable && str.StartsWith(PortableSecretPrefix, StringComparison.Ordinal))
                        {
                            var plain = str[PortableSecretPrefix.Length..];
                            arr[i] = DpapiSecretStore.Encrypt(plain);
                            count++;
                        }
                    }
                    else if (child is not null)
                    {
                        WalkAndConvert(child, toPortable, ref count);
                    }
                }
                break;
        }
    }

    private static bool IsAllowedEntryPath(string normalized)
    {
        if (string.IsNullOrWhiteSpace(normalized) ||
            normalized.StartsWith('/') ||
            normalized.Contains("..", StringComparison.Ordinal) ||
            Path.IsPathRooted(normalized))
        {
            return false;
        }

        var parts = normalized.Split('/');
        if (parts.Any(p => string.IsNullOrWhiteSpace(p) || p is "." or ".."))
        {
            return false;
        }

        if (parts.Length == 1)
        {
            return AllowedRootFiles.Contains(parts[0]);
        }

        return AllowedDirectories.Contains(parts[0]);
    }

    private static void WriteZipEntry(ZipArchive archive, string entryPath, byte[] bytes)
    {
        var entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void ValidatePassphrase(string? passphrase)
    {
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length < MinPassphraseLength)
        {
            throw new ArgumentException($"Passphrase must be at least {MinPassphraseLength} characters.", nameof(passphrase));
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            return false;
        }
    }
}
