using KryonDesk.Core.Agent;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class AcpActivityTimeoutTests
{
    [Fact]
    public void Touch_PreventsIdleTimeoutWhileActivelyWorking()
    {
        long nowMs = 1_000;
        TimeoutException? fired = null;
        using var watcher = new AcpActivityTimeout(
            "ACP request 'session/prompt'",
            idleTimeout: TimeSpan.FromSeconds(15),
            maxTotalTimeout: TimeSpan.FromHours(3),
            onTimedOut: ex => fired = ex,
            pollInterval: Timeout.InfiniteTimeSpan,
            clockMsProvider: () => nowMs);

        // Simulasikan aktivitas berkala tiap 5 detik selama 60 detik (jauh melampaui idle 15 detik)
        for (var i = 0; i < 12; i++)
        {
            nowMs += 5_000;
            watcher.Touch();
            watcher.EvaluateNow();
            Assert.Null(fired);
        }

        // Berhenti mengirim aktivitas selama 15 detik -> timeout inaktivitas harus terpicu
        nowMs += 15_000;
        watcher.EvaluateNow();

        Assert.NotNull(fired);
        Assert.Contains("inactivity", fired.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Inactivity_TriggersTimeoutExceptionWithInactivityMessage()
    {
        long nowMs = 1_000;
        var fireCount = 0;
        TimeoutException? fired = null;
        using var watcher = new AcpActivityTimeout(
            "ACP request 'session/prompt'",
            idleTimeout: TimeSpan.FromMinutes(15),
            maxTotalTimeout: TimeSpan.FromHours(3),
            onTimedOut: ex =>
            {
                fireCount++;
                fired = ex;
            },
            pollInterval: Timeout.InfiniteTimeSpan,
            clockMsProvider: () => nowMs);

        nowMs += (long)TimeSpan.FromMinutes(14).TotalMilliseconds + 59_000;
        watcher.EvaluateNow();
        Assert.Null(fired);
        Assert.Equal(0, fireCount);

        nowMs += 1_000;
        watcher.EvaluateNow();
        Assert.NotNull(fired);
        Assert.Equal(1, fireCount);
        Assert.Contains("inactivity", fired.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("session/prompt", fired.Message, StringComparison.OrdinalIgnoreCase);

        // Evaluasi ulang tidak boleh memicu callback kedua kalinya
        nowMs += 60_000;
        watcher.EvaluateNow();
        Assert.Equal(1, fireCount);
    }

    [Fact]
    public void PauseForApproval_SuspendsInactivityTimeoutUntilResumed()
    {
        long nowMs = 1_000;
        TimeoutException? fired = null;
        using var watcher = new AcpActivityTimeout(
            "ACP request 'session/prompt'",
            idleTimeout: TimeSpan.FromMinutes(15),
            maxTotalTimeout: TimeSpan.FromHours(3),
            onTimedOut: ex => fired = ex,
            pollInterval: Timeout.InfiniteTimeSpan,
            clockMsProvider: () => nowMs);

        watcher.PauseForApproval();
        nowMs += (long)TimeSpan.FromMinutes(45).TotalMilliseconds;
        watcher.EvaluateNow();
        Assert.Null(fired);

        // Resume mereset timestamp aktivitas terakhir
        watcher.ResumeAfterApproval();
        nowMs += (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        watcher.EvaluateNow();
        Assert.Null(fired);

        nowMs += (long)TimeSpan.FromMinutes(5).TotalMilliseconds;
        watcher.EvaluateNow();
        Assert.NotNull(fired);
        Assert.Contains("inactivity", fired.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MaxTotalTimeout_TriggersEvenWhenTouchKeepsFiring()
    {
        long nowMs = 1_000;
        TimeoutException? fired = null;
        using var watcher = new AcpActivityTimeout(
            "Copilot ACP request 'session/prompt'",
            idleTimeout: TimeSpan.FromMinutes(15),
            maxTotalTimeout: TimeSpan.FromHours(3),
            onTimedOut: ex => fired = ex,
            pollInterval: Timeout.InfiniteTimeSpan,
            clockMsProvider: () => nowMs);

        for (var elapsedMin = 10; elapsedMin <= 170; elapsedMin += 10)
        {
            nowMs += (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
            watcher.Touch();
            watcher.EvaluateNow();
            Assert.Null(fired);
        }

        nowMs += (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        watcher.Touch();
        watcher.EvaluateNow();

        Assert.NotNull(fired);
        Assert.Contains("maximum duration", fired.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RealTimer_FiresOnInactivity()
    {
        var tcs = new TaskCompletionSource<TimeoutException>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new AcpActivityTimeout(
            "ACP request 'session/prompt'",
            idleTimeout: TimeSpan.FromMilliseconds(80),
            maxTotalTimeout: TimeSpan.FromSeconds(10),
            onTimedOut: ex => tcs.TrySetResult(ex),
            pollInterval: TimeSpan.FromMilliseconds(20));

        var ex = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("inactivity", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
