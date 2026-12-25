using System.Diagnostics;
using System.Text;
using KryonDesk.Core.Security;

namespace KryonDesk.Core.Agent;

public sealed record TerminalRunResult(
    int ExitCode,
    bool WasCancelled,
    string CombinedOutput,
    TimeSpan Duration);

// Layanan Built-in Terminal dengan live streaming stdout/stderr baris-demi-baris,
// deteksi otomatis PowerShell 7 (pwsh) -> Windows PowerShell, redaksi rahasia, dan kill process tree
public sealed class InteractiveTerminalService : IDisposable
{
    private readonly SecretRedactor _redactor;
    private readonly object _procLock = new();
    private Process? _activeProcess;
    private CancellationTokenSource? _activeCts;

    public InteractiveTerminalService(SecretRedactor redactor)
    {
        _redactor = redactor;
    }

    public bool IsRunning
    {
        get
        {
            lock (_procLock)
            {
                if (_activeProcess is null) return false;
                try
                {
                    return !_activeProcess.HasExited;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }
        }
    }

    public static string ResolvePreferredShell()
    {
        try
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var pwsh = Path.Combine(dir, "pwsh.exe");
                if (File.Exists(pwsh))
                {
                    return pwsh;
                }
            }
        }
        catch { }

        return "powershell.exe";
    }

    public async Task<TerminalRunResult> RunCommandAsync(
        string command,
        string workingDirectory,
        Action<string, bool>? onOutputLine,
        CancellationToken externalCt = default)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return new TerminalRunResult(0, false, string.Empty, TimeSpan.Zero);
        }

        var safeCwd = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : AppContext.BaseDirectory;

        var shellExe = ResolvePreferredShell();
        var psi = new ProcessStartInfo(shellExe)
        {
            WorkingDirectory = safeCwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-NoLogo");
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);

        var sw = Stopwatch.StartNew();
        var combined = new StringBuilder();
        var outputLock = new object();
        var callbacksStopped = false;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };

        CancellationTokenSource? prevCts;
        Process? prevProc;
        lock (_procLock)
        {
            prevCts = _activeCts;
            prevProc = _activeProcess;
            _activeCts = linkedCts;
            _activeProcess = null;
        }

        // Batalkan proses sebelumnya di luar _procLock agar tidak menahan lock saat kill
        try { prevCts?.Cancel(); } catch { }
        if (prevProc is not null)
        {
            TryKillProcessTree(prevProc, waitForExit: false);
        }

        void AppendLine(string? raw, bool isError)
        {
            if (raw is null) return;
            var redacted = _redactor.Redact(raw);
            // Sinkronisasi append & callback agar listener non-thread-safe (mis. List.Add) tidak kena data race stdout vs stderr
            lock (outputLock)
            {
                if (callbacksStopped) return;
                if (combined.Length < 120_000)
                {
                    combined.AppendLine(redacted);
                }
                onOutputLine?.Invoke(redacted, isError);
            }
        }

        var stdoutEof = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrEof = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                stdoutEof.TrySetResult(true);
                return;
            }
            AppendLine(e.Data, isError: false);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                stderrEof.TrySetResult(true);
                return;
            }
            AppendLine(e.Data, isError: true);
        };

        var wasCancelled = false;
        var exitCode = -1;
        var readingStarted = false;
        try
        {
            if (linkedCts.IsCancellationRequested)
            {
                wasCancelled = true;
            }
            else if (!proc.Start())
            {
                return new TerminalRunResult(-1, false, "Failed to start shell process.", sw.Elapsed);
            }
            else
            {
                // Set _activeProcess hanya SETELAH proc.Start() berhasil agar IsRunning tidak melempar InvalidOperationException
                bool cancelledDuringStart;
                lock (_procLock)
                {
                    cancelledDuringStart = linkedCts.IsCancellationRequested || !ReferenceEquals(_activeCts, linkedCts);
                    if (!cancelledDuringStart)
                    {
                        _activeProcess = proc;
                    }
                }

                if (cancelledDuringStart)
                {
                    wasCancelled = true;
                    TryKillProcessTree(proc, waitForExit: true);
                }
                else
                {
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    readingStarted = true;

                    try
                    {
                        await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
                        exitCode = proc.ExitCode;

                        // Tunggu EOF stdout & stderr dengan batas waktu singkat pasca-exit agar tidak deadlock bila child mewarisi pipe
                        var allEof = Task.WhenAll(stdoutEof.Task, stderrEof.Task);
                        using var flushCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        try
                        {
                            await allEof.WaitAsync(flushCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            TryCancelAsyncReads(proc, !stdoutEof.Task.IsCompleted, !stderrEof.Task.IsCompleted);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        wasCancelled = true;
                        TryKillProcessTree(proc, waitForExit: true);
                        TryCancelAsyncReads(proc, !stdoutEof.Task.IsCompleted, !stderrEof.Task.IsCompleted);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppendLine($"[Terminal Error] {ex.Message}", isError: true);
        }
        finally
        {
            sw.Stop();
            if (readingStarted)
            {
                TryCancelAsyncReads(proc, !stdoutEof.Task.IsCompleted, !stderrEof.Task.IsCompleted);
            }
            lock (outputLock)
            {
                callbacksStopped = true;
            }
            stdoutEof.TrySetResult(false);
            stderrEof.TrySetResult(false);
            lock (_procLock)
            {
                if (ReferenceEquals(_activeProcess, proc))
                {
                    _activeProcess = null;
                }
                if (ReferenceEquals(_activeCts, linkedCts))
                {
                    _activeCts = null;
                }
            }
            try { proc.Dispose(); } catch { }
        }

        string finalOutput;
        lock (outputLock)
        {
            finalOutput = combined.ToString().TrimEnd();
        }

        return new TerminalRunResult(exitCode, wasCancelled, finalOutput, sw.Elapsed);
    }

    public void CancelRunning()
    {
        CancellationTokenSource? cts;
        Process? proc;
        lock (_procLock)
        {
            cts = _activeCts;
            proc = _activeProcess;
        }

        // Lepas _procLock sebelum membatalkan dan kill proses agar tidak memblokir UI thread
        try { cts?.Cancel(); } catch { }
        if (proc is not null)
        {
            TryKillProcessTree(proc, waitForExit: false);
        }
    }

    public static string FormatOutputForChat(string command, int exitCode, string output, int maxChars = 6000)
    {
        var trimmed = (output ?? string.Empty).Trim();
        if (trimmed.Length > maxChars)
        {
            trimmed = "...[earlier output truncated]\n" + trimmed[^maxChars..];
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Terminal command `{command.Trim()}` exited with code **{exitCode}**:");
        sb.AppendLine("```text");
        sb.AppendLine(string.IsNullOrWhiteSpace(trimmed) ? "(no output)" : trimmed);
        sb.AppendLine("```");
        if (exitCode != 0)
        {
            sb.Append("Please diagnose this error and suggest or apply a fix.");
        }
        return sb.ToString();
    }

    private static void TryCancelAsyncReads(Process proc, bool cancelStdout, bool cancelStderr)
    {
        if (cancelStdout)
        {
            try { proc.CancelOutputRead(); } catch { }
        }
        if (cancelStderr)
        {
            try { proc.CancelErrorRead(); } catch { }
        }
    }

    private static void TryKillProcessTree(Process proc, bool waitForExit = true)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                if (waitForExit)
                {
                    proc.WaitForExit(1500);
                }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        CancelRunning();
    }
}
