using KryonDesk.Core.Agent;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class AcpActivityTimeoutTests
{
    [Fact]
    public async Task Touch_PreventsIdleTimeoutWhileActivelyWorking()
    {
        TimeoutException? fired = null;
        using var watcher = new AcpActivityTimeout(
            "ACP request 'session/prompt'",
            idleTimeout: TimeSpan.FromMilliseconds(550),
            maxTotalTimeout: TimeSpan.FromSeconds(5),
            onTimedOut: ex => Volatile.Write(ref fired, ex),
            pollInterval: TimeSpan.FromMilliseconds(35));

        // Kirim aktivitas berkala melampaui idleTimeout (total > 750ms > 550ms)
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 780)
        {
            await Task.Delay(60);
            watcher.Touch();
        }

        Assert.Null(Volatile.Read(ref fired));
    }

    [Fact]
    public async Task Inactivity_TriggersTimeoutExceptionWithInactivityMessage()
    {
        var tcs = new TaskCompletionSource<TimeoutException>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new AcpActivityTimeout(
            "ACP request 'session/prompt'",
            idleTimeout: TimeSpan.FromMilliseconds(140),
            maxTotalTimeout: TimeSpan.FromSeconds(5),
            onTimedOut: ex => tcs.TrySetResult(ex),
            pollInterval: TimeSpan.FromMilliseconds(25));

        var ex = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains("inactivity", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("session/prompt", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PauseForApproval_SuspendsInactivityTimeoutUntilResumed()
    {
        var tcs = new TaskCompletionSource<TimeoutException>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new AcpActivityTimeout(
            "ACP request 'session/prompt'",
            idleTimeout: TimeSpan.FromMilliseconds(180),
            maxTotalTimeout: TimeSpan.FromSeconds(5),
            onTimedOut: ex => tcs.TrySetResult(ex),
            pollInterval: TimeSpan.FromMilliseconds(30));

        watcher.PauseForApproval();
        await Task.Delay(420);
        Assert.False(tcs.Task.IsCompleted);

        watcher.ResumeAfterApproval();
        var ex = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains("inactivity", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MaxTotalTimeout_TriggersEvenWhenTouchKeepsFiring()
    {
        var tcs = new TaskCompletionSource<TimeoutException>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new AcpActivityTimeout(
            "Copilot ACP request 'session/prompt'",
            idleTimeout: TimeSpan.FromSeconds(10),
            maxTotalTimeout: TimeSpan.FromMilliseconds(180),
            onTimedOut: ex => tcs.TrySetResult(ex),
            pollInterval: TimeSpan.FromMilliseconds(25));

        var cts = new CancellationTokenSource();
        var toucher = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                watcher.Touch();
                await Task.Delay(30, cts.Token).ConfigureAwait(false);
            }
        });

        try
        {
            var ex = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Contains("maximum duration", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            cts.Cancel();
            try { await toucher; } catch (OperationCanceledException) { }
            cts.Dispose();
        }
    }
}
