using KryonDesk.Core.Models;

namespace KryonDesk.Core.Automations;

// Penjadwal latar ringan untuk menjalankan tugas Automation secara berkala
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

    public static bool IsDue(AutomationTask task, DateTimeOffset nowUtc)
    {
        if (!task.Enabled || task.IntervalMinutes <= 0 || string.IsNullOrWhiteSpace(task.Prompt))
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
