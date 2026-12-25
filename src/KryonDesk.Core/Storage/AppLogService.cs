using System.Text;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;

namespace KryonDesk.Core.Storage;

// Service logging terstruktur dengan redaksi secret otomatis ke file harian & event UI
public sealed class AppLogService
{
    private readonly PortablePaths _paths;
    private readonly SecretRedactor _redactor;
    private readonly Lock _lock = new();
    private readonly List<AppLogEntry> _buffer = [];
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private const int MaxBufferEntries = 500;

    public event Action<AppLogEntry>? LogAdded;

    public AppLogService(PortablePaths paths, SecretRedactor redactor)
    {
        _paths = paths;
        _redactor = redactor;
        _paths.EnsureDirectories();
    }

    public IReadOnlyList<AppLogEntry> GetRecentEntries()
    {
        lock (_lock)
        {
            return [.. _buffer];
        }
    }

    public void Info(string category, string message) => Write("INFO", category, message);
    public void Warn(string category, string message) => Write("WARN", category, message);
    public void Error(string category, string message, Exception? ex = null)
        => Write("ERROR", category, ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    public void Write(string level, string category, string message)
    {
        var safeMessage = _redactor.Redact(message);
        var entry = new AppLogEntry
        {
            Timestamp = DateTimeOffset.Now,
            Level = level,
            Category = category,
            Message = safeMessage
        };

        lock (_lock)
        {
            _buffer.Add(entry);
            if (_buffer.Count > MaxBufferEntries)
            {
                _buffer.RemoveAt(0);
            }

            try
            {
                Directory.CreateDirectory(_paths.LogsDirectory);
                var line = $"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{entry.Level,-5}] [{entry.Category}] {entry.Message}{Environment.NewLine}";
                var path = _paths.GetDailyLogFile(entry.Timestamp);
                using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(fs, Utf8NoBom);
                writer.Write(line);
            }
            catch
            {
                // Jangan ganggu aliran utama aplikasi bila penulisan log gagal
            }
        }

        var handlers = LogAdded;
        if (handlers is not null)
        {
            foreach (var d in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<AppLogEntry>)d)(entry);
                }
                catch
                {
                    // Isolasi error subscriber LogAdded agar tidak mengganggu pemanggil atau subscriber lain
                }
            }
        }
    }

    public void ClearBuffer()
    {
        lock (_lock)
        {
            _buffer.Clear();
        }
    }
}
