using Cronos;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Automations;

// Penjadwal latar untuk tugas Automation berbasis interval menit maupun ekspresi Cron 5-field (Cronos)
public sealed class AutomationSchedulerService : IDisposable
{
    private readonly Func<IReadOnlyList<AutomationTask>> _getTasks;
    private readonly Func<AutomationTask, CancellationToken, Task> _executeTask;
    private readonly CancellationTokenSource _cts = new();
    private PeriodicTimer? _timer;
    private Task? _loopTask;

    public AutomationSchedulerService(
        Func<IReadOnlyList<AutomationTask>> getTasks,
        Func<AutomationTask, CancellationToken, Task> executeTask)
    {
        _getTasks = getTasks;
        _executeTask = executeTask;
    }

    public void Start()
    {
        if (_loopTask is not null) return;
        _timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        _loopTask = Task.Run(RunLoopAsync);
    }

    private async Task RunLoopAsync()
    {
        try
        {
            while (_timer is not null && await _timer.WaitForNextTickAsync(_cts.Token))
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var task in _getTasks().Where(t => IsDue(t, now)))
                {
                    if (_cts.IsCancellationRequested) break;
                    await _executeTask(task, _cts.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Berhenti normal saat aplikasi ditutup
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
            var anchor = task.LastRunAt?.ToUniversalTime() ?? fromUtc;
            return anchor.AddMinutes(task.IntervalMinutes);
        }

        return null;
    }

    public static bool IsDue(AutomationTask task, DateTimeOffset nowUtc, TimeZoneInfo? timeZone = null)
    {
        if (!task.Enabled || string.IsNullOrWhiteSpace(task.Prompt))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(task.CronExpression))
        {
            if (!TryParseCron(task.CronExpression, out var cron, out _) || cron is null)
            {
                return false;
            }

            var tz = timeZone ?? TimeZoneInfo.Local;
            var reference = task.LastRunAt?.ToUniversalTime() ?? nowUtc.ToUniversalTime().AddMinutes(-1);
            var next = cron.GetNextOccurrence(reference, tz);
            return next.HasValue && next.Value <= nowUtc.ToUniversalTime();
        }

        if (task.IntervalMinutes <= 0)
        {
            return false;
        }

        if (task.LastRunAt is null)
        {
            return true;
        }

        return (nowUtc - task.LastRunAt.Value).TotalMinutes >= task.IntervalMinutes;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _timer?.Dispose();
        _cts.Dispose();
    }
}
