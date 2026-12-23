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
                return _activeProcess is not null && !_activeProcess.HasExited;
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

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };

        lock (_procLock)
        {
            _activeCts?.Cancel();
            _activeCts = linkedCts;
            _activeProcess = proc;
        }

        void AppendLine(string? raw, bool isError)
        {
            if (raw is null) return;
            var redacted = _redactor.Redact(raw);
            lock (outputLock)
            {
                if (combined.Length < 120_000)
                {
                    combined.AppendLine(redacted);
                }
            }
            onOutputLine?.Invoke(redacted, isError);
        }

        proc.OutputDataReceived += (_, e) => AppendLine(e.Data, isError: false);
        proc.ErrorDataReceived += (_, e) => AppendLine(e.Data, isError: true);

        var wasCancelled = false;
        var exitCode = -1;
        try
        {
            if (!proc.Start())
            {
                return new TerminalRunResult(-1, false, "Failed to start shell process.", sw.Elapsed);
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            try
            {
                await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
                // Tunggu flush async event handlers
                proc.WaitForExit();
                exitCode = proc.ExitCode;
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
                TryKillProcessTree(proc);
            }
        }
        catch (Exception ex)
        {
            AppendLine($"[Terminal Error] {ex.Message}", isError: true);
        }
        finally
        {
            sw.Stop();
            lock (_procLock)
            {
                if (ReferenceEquals(_activeProcess, proc))
                {
                    _activeProcess = null;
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
        lock (_procLock)
        {
            try { _activeCts?.Cancel(); } catch { }
            if (_activeProcess is not null)
            {
                TryKillProcessTree(_activeProcess);
            }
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

    private static void TryKillProcessTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1500);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        CancelRunning();
    }
}
