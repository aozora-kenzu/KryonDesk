using KryonDesk.Core.Agent;
using KryonDesk.Core.Git;
using KryonDesk.Core.Security;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class GitWorkbenchAndTerminalTests : IDisposable
{
    private readonly string _tempDir;

    public GitWorkbenchAndTerminalTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kryondesk-wb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void ParsePorcelainStatus_SeparatesStagedUnstagedAndUntrackedFiles()
    {
        const string sample =
            "M  src/App.cs\n" +
            " M src/View.axaml\n" +
            "MM src/Both.cs\n" +
            "R  old.cs -> new.cs\n" +
            "?? notes/todo.md\n";

        var entries = GitService.ParsePorcelainStatus(sample);

        Assert.Contains(entries, e => e.RelativePath == "src/App.cs" && e.IsStaged && e.DisplayStatus == "M");
        Assert.Contains(entries, e => e.RelativePath == "src/View.axaml" && !e.IsStaged && !e.IsUntracked && e.DisplayStatus == "M");
        Assert.Contains(entries, e => e.RelativePath == "src/Both.cs" && e.IsStaged);
        Assert.Contains(entries, e => e.RelativePath == "src/Both.cs" && !e.IsStaged);
        Assert.Contains(entries, e => e.RelativePath == "new.cs" && e.IsStaged && e.DisplayStatus == "R");
        Assert.Contains(entries, e => e.RelativePath == "notes/todo.md" && !e.IsStaged && e.IsUntracked && e.DisplayStatus == "U");
    }

    [Fact]
    public async Task InteractiveTerminalService_StreamsOutputRedactsSecretsAndFormatsForChat()
    {
        var redactor = new SecretRedactor();
        const string secret = "sk-live-secret-token-999888";
        redactor.RegisterSecret(secret);

        using var terminal = new InteractiveTerminalService(redactor);
        var streamed = new List<(string Line, bool IsError)>();

        var result = await terminal.RunCommandAsync(
            $"Write-Output 'hello {secret}'; [Console]::Error.WriteLine('sample stderr')",
            _tempDir,
            (line, isErr) => streamed.Add((line, isErr)));

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.WasCancelled);
        Assert.DoesNotContain(secret, result.CombinedOutput);
        Assert.Contains("[REDACTED]", result.CombinedOutput);
        Assert.Contains(streamed, s => !s.IsError && s.Line.Contains("hello [REDACTED]"));
        Assert.Contains(streamed, s => s.IsError && s.Line.Contains("sample stderr"));

        var chatPrompt = InteractiveTerminalService.FormatOutputForChat("dotnet build", 1, "error CS0103: missing symbol");
        Assert.Contains("exited with code **1**", chatPrompt);
        Assert.Contains("error CS0103", chatPrompt);
        Assert.Contains("diagnose this error", chatPrompt);
    }

    [Fact]
    public async Task InteractiveTerminalService_CancelRunning_TerminatesNestedChildServerProcessTree()
    {
        var redactor = new SecretRedactor();
        using var terminal = new InteractiveTerminalService(redactor);
        var childPidTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var childPid = 0;

        // Simulasikan pola server bertingkat (npm start -> node.exe) menggunakan child PowerShell tidur 30 detik
        const string nestedCommand =
            "$child = Start-Process -FilePath 'powershell.exe' -ArgumentList '-NoLogo','-NoProfile','-Command','Start-Sleep -Seconds 30' -NoNewWindow -PassThru; " +
            "Write-Output \"CHILD_PID=$($child.Id)\"; " +
            "Wait-Process -Id $child.Id";

        try
        {
            var runTask = terminal.RunCommandAsync(
                nestedCommand,
                _tempDir,
                (line, _) =>
                {
                    if (line.StartsWith("CHILD_PID=", StringComparison.Ordinal) &&
                        int.TryParse(line["CHILD_PID=".Length..].Trim(), out var parsed))
                    {
                        childPidTcs.TrySetResult(parsed);
                    }
                });

            childPid = await childPidTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(IsProcessAlive(childPid), $"Expected nested child PID {childPid} to be running before Stop.");

            terminal.CancelRunning();

            var result = await runTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(result.WasCancelled);
            Assert.False(terminal.IsRunning);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && IsProcessAlive(childPid))
            {
                await Task.Delay(100);
            }

            Assert.False(IsProcessAlive(childPid), $"Expected nested child PID {childPid} to be terminated after Stop.");
        }
        finally
        {
            if (childPid > 0 && IsProcessAlive(childPid))
            {
                try
                {
                    using var leftover = System.Diagnostics.Process.GetProcessById(childPid);
                    leftover.Kill(entireProcessTree: true);
                }
                catch { }
            }
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
