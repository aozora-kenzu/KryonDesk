using System.Collections.Concurrent;
using Cronos;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Automations;

// Penjadwal latar untuk tugas Automation berbasis interval menit maupun ekspresi Cron 5-field (Cronos)
public sealed class AutomationSchedulerService : IDisposable
{
    private static readonly TimeSpan MaxInitialCronLookback = TimeSpan.FromMinutes(5);

    private readonly Func<IReadOnlyList<AutomationTask>> _getTasks;
    private readonly Func<AutomationTask, CancellationToken, Task> _executeTask;
    private readonly Action<string, Exception?>? _onError;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cronFirstSeenUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastTriggeredUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _startLock = new();
    private PeriodicTimer? _timer;
    private Task? _loopTask;
    private int _disposed;

    public AutomationSchedulerService(
        Func<IReadOnlyList<AutomationTask>> getTasks,
        Func<AutomationTask, CancellationToken, Task> executeTask,
        Action<string, Exception?>? onError = null,
        int maxConcurrency = 2)
    {
        _getTasks = getTasks;
        _executeTask = executeTask;
        _onError = onError;
        var limit = Math.Clamp(maxConcurrency, 1, 8);
        _concurrencyGate = new SemaphoreSlim(limit, limit);
    }

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_startLock)
        {
            if (_loopTask is not null || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            _loopTask = Task.Run(RunLoopAsync);
        }
    }

    public bool IsTaskInFlight(string taskId)
        => !string.IsNullOrWhiteSpace(taskId) && _inFlight.ContainsKey(taskId);

    private async Task RunLoopAsync()
    {
        try
        {
            while (_timer is not null && await _timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                IReadOnlyList<AutomationTask> tasks;
                try
                {
                    tasks = _getTasks() ?? [];
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ReportError("Failed to read automation tasks snapshot.", ex);
                    continue;
                }

                var nowUtc = DateTimeOffset.UtcNow;
                foreach (var task in tasks)
                {
                    if (_cts.IsCancellationRequested)
                    {
                        break;
                    }

                    var taskKey = string.IsNullOrWhiteSpace(task.Id) ? task.Name : task.Id;
                    if (string.IsNullOrWhiteSpace(taskKey) || _inFlight.ContainsKey(taskKey))
                    {
                        continue;
                    }

                    DateTimeOffset? effectiveAnchor = ResolveTaskReferenceAnchor(task, taskKey, nowUtc);
                    if (!IsDueWithAnchor(task, nowUtc, TimeZoneInfo.Local, effectiveAnchor))
                    {
                        continue;
                    }

                    if (!_inFlight.TryAdd(taskKey, 0))
                    {
                        continue;
                    }

                    // Catat timestamp pemicu di memori agar task yang di-skip tidak terpicu berulang setiap 30 detik
                    _lastTriggeredUtc[taskKey] = nowUtc;
                    _ = ExecuteTaskIsolatedAsync(task, taskKey, _cts.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Berhenti normal saat aplikasi ditutup
        }
        catch (ObjectDisposedException)
        {
            // Timer/CTS sudah di-dispose saat shutdown
        }
        catch (Exception ex)
        {
            ReportError("Unexpected error in automation scheduler loop.", ex);
        }
    }

    private DateTimeOffset? ResolveTaskReferenceAnchor(AutomationTask task, string taskKey, DateTimeOffset nowUtc)
    {
        DateTimeOffset? lastKnown = task.LastRunAt?.ToUniversalTime();
        if (_lastTriggeredUtc.TryGetValue(taskKey, out var lastTriggered))
        {
            if (!lastKnown.HasValue || lastTriggered > lastKnown.Value)
            {
                lastKnown = lastTriggered;
            }
        }

        if (lastKnown.HasValue)
        {
            return lastKnown.Value;
        }

        if (!string.IsNullOrWhiteSpace(task.CronExpression))
        {
            // Simpan waktu pertama kali task Cron terlihat agar penundaan tick > 1 menit tetap mengeksekusi jadwal dalam jendela 5 menit
            var firstSeen = _cronFirstSeenUtc.GetOrAdd(taskKey, _ => nowUtc.AddMinutes(-1));
            var minAllowed = nowUtc - MaxInitialCronLookback;
            if (firstSeen < minAllowed)
            {
                firstSeen = minAllowed;
                _cronFirstSeenUtc[taskKey] = firstSeen;
            }
            return firstSeen <= nowUtc ? firstSeen : nowUtc.AddMinutes(-1);
        }

        return null;
    }

    internal async Task ExecuteTaskIsolatedAsync(AutomationTask task, string taskKey, CancellationToken ct)
    {
        var acquired = false;
        try
        {
            await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            await _executeTask(task, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Dibatalkan karena aplikasi ditutup
        }
        catch (ObjectDisposedException)
        {
            // Scheduler sudah di-dispose
        }
        catch (Exception ex)
        {
            ReportError($"Automation task '{task.Name}' ({taskKey}) execution failed.", ex);
        }
        finally
        {
            if (acquired)
            {
                try { _concurrencyGate.Release(); } catch (ObjectDisposedException) { }
            }

            _inFlight.TryRemove(taskKey, out _);
        }
    }

    private void ReportError(string message, Exception? ex)
    {
        try
        {
            _onError?.Invoke(message, ex);
        }
        catch
        {
            // Jangan biarkan callback error menjatuhkan loop scheduler
        }
    }

    public static bool TryParseCron(string? raw, out CronExpression? parsed, out string? error)
    {
        parsed = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        try
        {
            parsed = CronExpression.Parse(raw.Trim(), CronFormat.Standard);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static DateTimeOffset? GetNextOccurrenceUtc(AutomationTask task, DateTimeOffset fromUtc, TimeZoneInfo? timeZone = null)
    {
        var tz = timeZone ?? TimeZoneInfo.Local;
        if (TryParseCron(task.CronExpression, out var cron, out _) && cron is not null)
        {
            return cron.GetNextOccurrence(fromUtc, tz);
        }

        if (task.IntervalMinutes > 0)
        {
            var utcFrom = fromUtc.ToUniversalTime();
            if (task.LastRunAt is null)
            {
                return utcFrom;
            }

            var next = task.LastRunAt.Value.ToUniversalTime().AddMinutes(task.IntervalMinutes);
            return next < utcFrom ? utcFrom : next;
        }

        return null;
    }

    public static bool IsDue(AutomationTask task, DateTimeOffset nowUtc, TimeZoneInfo? timeZone = null)
        => IsDueWithAnchor(task, nowUtc, timeZone, fallbackReferenceUtc: null);

    public static bool IsDueWithAnchor(
        AutomationTask task,
        DateTimeOffset nowUtc,
        TimeZoneInfo? timeZone = null,
        DateTimeOffset? fallbackReferenceUtc = null)
    {
        if (!task.Enabled || string.IsNullOrWhiteSpace(task.Prompt))
        {
            return false;
        }

        var utcNow = nowUtc.ToUniversalTime();

        if (!string.IsNullOrWhiteSpace(task.CronExpression))
        {
            if (!TryParseCron(task.CronExpression, out var cron, out _) || cron is null)
            {
                return false;
            }

            var tz = timeZone ?? TimeZoneInfo.Local;
            DateTimeOffset reference;
            if (task.LastRunAt.HasValue)
            {
                var lastRun = task.LastRunAt.Value.ToUniversalTime();
                reference = fallbackReferenceUtc.HasValue && fallbackReferenceUtc.Value.ToUniversalTime() > lastRun
                    ? fallbackReferenceUtc.Value.ToUniversalTime()
                    : lastRun;
            }
            else if (fallbackReferenceUtc.HasValue)
            {
                var anchor = fallbackReferenceUtc.Value.ToUniversalTime();
                var minLookback = utcNow - MaxInitialCronLookback;
                if (anchor < minLookback)
                {
                    anchor = minLookback;
                }
                reference = anchor <= utcNow ? anchor : utcNow.AddMinutes(-1);
            }
            else
            {
                reference = utcNow.AddMinutes(-1);
            }

            var next = cron.GetNextOccurrence(reference, tz);
            return next.HasValue && next.Value <= utcNow;
        }

        if (task.IntervalMinutes <= 0)
        {
            return false;
        }

        var effectiveLastRun = task.LastRunAt?.ToUniversalTime();
        if (fallbackReferenceUtc.HasValue)
        {
            var fallbackUtc = fallbackReferenceUtc.Value.ToUniversalTime();
            if (!effectiveLastRun.HasValue || fallbackUtc > effectiveLastRun.Value)
            {
                effectiveLastRun = fallbackUtc;
            }
        }

        if (effectiveLastRun is null)
        {
            return true;
        }

        return (utcNow - effectiveLastRun.Value).TotalMinutes >= task.IntervalMinutes;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _cts.Cancel(); } catch { }
        try { _timer?.Dispose(); } catch { }

        if (_loopTask is not null)
        {
            try { _loopTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }

        try { _cts.Dispose(); } catch { }
        try { _concurrencyGate.Dispose(); } catch { }
    }
}
