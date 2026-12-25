using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KryonDesk.Core.Storage;

// Utilitas baca/tulis JSON atomic dengan per-file lock, flush ke disk, retry I/O transien, dan backup file korup
public static class JsonFileStore
{
    private static readonly ConcurrentDictionary<string, Lock> FileLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly int[] RetryDelaysMs = [20, 40, 60, 80, 100];

    public static readonly JsonSerializerOptions DefaultOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private static Lock GetFileLock(string filePath)
    {
        string normalized;
        try
        {
            normalized = Path.GetFullPath(filePath);
        }
        catch
        {
            normalized = filePath;
        }

        return FileLocks.GetOrAdd(normalized, static _ => new Lock());
    }

    public static T LoadOrDefault<T>(string filePath, Func<T> factory)
    {
        lock (GetFileLock(filePath))
        {
            if (!File.Exists(filePath))
            {
                return factory();
            }

            string json;
            var attempt = 0;
            while (true)
            {
                try
                {
                    using var fs = new FileStream(
                        filePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    json = sr.ReadToEnd();
                    break;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return factory();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt >= RetryDelaysMs.Length)
                    {
                        // Jangan diam-diam kembalikan koleksi kosong pada error I/O persisten agar tidak menimpa data asli saat save berikutnya
                        throw;
                    }

                    Thread.Sleep(RetryDelaysMs[attempt++]);
                }
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                return factory();
            }

            try
            {
                return JsonSerializer.Deserialize<T>(json, DefaultOptions) ?? factory();
            }
            catch (JsonException)
            {
                // Cadangkan file JSON rusak sebelum mengembalikan nilai default agar data lama tetap bisa diinspeksi
                BackupCorruptFile(filePath);
                return factory();
            }
        }
    }

    public static void SaveAtomic<T>(string filePath, T value)
    {
        lock (GetFileLock(filePath))
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(value, DefaultOptions);
            var attempt = 0;

            while (true)
            {
                var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    using (var fs = new FileStream(
                        tempPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        bufferSize: 4096,
                        FileOptions.None))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(flushToDisk: true);
                    }

                    File.Move(tempPath, filePath, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    TryDeleteTemp(tempPath);
                    if (attempt >= RetryDelaysMs.Length)
                    {
                        throw;
                    }

                    Thread.Sleep(RetryDelaysMs[attempt++]);
                }
                finally
                {
                    TryDeleteTemp(tempPath);
                }
            }
        }
    }

    private static void BackupCorruptFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return;
            }

            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss");
            var backupPath = $"{filePath}.corrupt.{stamp}";
            if (File.Exists(backupPath))
            {
                backupPath = $"{filePath}.corrupt.{stamp}.{Guid.NewGuid().ToString("N")[..6]}";
            }

            File.Copy(filePath, backupPath, overwrite: false);
        }
        catch
        {
            // Abaikan kegagalan backup file rusak agar pemulihan default tetap berjalan
        }
    }

    private static void TryDeleteTemp(string tempPath)
    {
        if (File.Exists(tempPath))
        {
            try { File.Delete(tempPath); } catch { /* abaikan cleanup gagal */ }
        }
    }
}
