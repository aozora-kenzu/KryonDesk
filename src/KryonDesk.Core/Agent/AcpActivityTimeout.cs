namespace KryonDesk.Core.Agent;

// Pengawas timeout berbasis aktivitas untuk request ACP panjang (session/prompt):
// reset saat ada output/event baru dan dijeda otomatis selama menunggu konfirmasi user
public sealed class AcpActivityTimeout : IDisposable
{
    private readonly string _label;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan _maxTotalTimeout;
    private readonly Action<TimeoutException> _onTimedOut;
    private readonly Func<long> _clockMs;
    private readonly long _startedTicks;
    private long _lastActivityTicks;
    private int _approvalPauseCount;
    private int _triggered;
    private int _disposed;
    private readonly Timer _timer;

    public AcpActivityTimeout(
        string label,
        TimeSpan idleTimeout,
        TimeSpan maxTotalTimeout,
        Action<TimeoutException> onTimedOut,
        TimeSpan? pollInterval = null,
        Func<long>? clockMsProvider = null)
    {
        _label = string.IsNullOrWhiteSpace(label) ? "ACP request" : label;
        _idleTimeout = idleTimeout > TimeSpan.Zero ? idleTimeout : TimeSpan.FromMinutes(15);
        _maxTotalTimeout = maxTotalTimeout;
        _onTimedOut = onTimedOut ?? throw new ArgumentNullException(nameof(onTimedOut));
        _clockMs = clockMsProvider ?? DefaultClockMs;
        _startedTicks = _clockMs();
        _lastActivityTicks = _startedTicks;

        var interval = pollInterval ?? ComputeDefaultPollInterval(_idleTimeout);
        _timer = new Timer(CheckElapsed, null, interval, interval);
    }

    public void Touch()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Interlocked.Exchange(ref _lastActivityTicks, _clockMs());
    }

    public void PauseForApproval()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Interlocked.Increment(ref _approvalPauseCount);
        Touch();
    }

    public void ResumeAfterApproval()
    {
        while (true)
        {
            var current = Volatile.Read(ref _approvalPauseCount);
            if (current <= 0) break;
            if (Interlocked.CompareExchange(ref _approvalPauseCount, current - 1, current) == current)
            {
                break;
            }
        }
        Touch();
    }

    // Hook internal agar unit test dapat mengevaluasi timeout secara deterministik tanpa menunggu wall-clock
    internal void EvaluateNow() => CheckElapsed(null);

    private void CheckElapsed(object? _)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _triggered) != 0)
        {
            return;
        }

        var now = _clockMs();

        if (_maxTotalTimeout != Timeout.InfiniteTimeSpan &&
            _maxTotalTimeout > TimeSpan.Zero &&
            now - _startedTicks >= _maxTotalTimeout.TotalMilliseconds)
        {
            Trigger(new TimeoutException($"{_label} exceeded maximum duration ({_maxTotalTimeout.TotalMinutes:0.#}m)."));
            return;
        }

        if (Volatile.Read(ref _approvalPauseCount) > 0)
        {
            return;
        }

        var idleMs = now - Volatile.Read(ref _lastActivityTicks);
        if (idleMs >= _idleTimeout.TotalMilliseconds)
        {
            Trigger(new TimeoutException($"{_label} timed out after {_idleTimeout.TotalSeconds:0.#}s of inactivity."));
        }
    }

    private void Trigger(TimeoutException ex)
    {
        if (Interlocked.Exchange(ref _triggered, 1) != 0)
        {
            return;
        }

        try { _timer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        _onTimedOut(ex);
    }

    private static long DefaultClockMs() => Environment.TickCount64;

    private static TimeSpan ComputeDefaultPollInterval(TimeSpan idleTimeout)
    {
        var candidateMs = Math.Clamp(idleTimeout.TotalMilliseconds / 10.0, 100.0, 10_000.0);
        return TimeSpan.FromMilliseconds(candidateMs);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _timer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        _timer.Dispose();
    }
}
