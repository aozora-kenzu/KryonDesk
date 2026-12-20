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
                File.AppendAllText(_paths.GetDailyLogFile(entry.Timestamp), line, Encoding.UTF8);
            }
            catch
            {
                // Jangan ganggu aliran utama aplikasi bila penulisan log gagal
            }
        }

        LogAdded?.Invoke(entry);
    }

    public void ClearBuffer()
    {
        lock (_lock)
        {
            _buffer.Clear();
        }
    }
}
