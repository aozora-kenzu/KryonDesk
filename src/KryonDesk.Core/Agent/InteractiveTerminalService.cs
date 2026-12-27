using System.Diagnostics;
using System.Runtime.InteropServices;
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
    private int _activePid;
    private WindowsProcessJob? _activeJob;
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
        WindowsProcessJob? prevJob;
        Process? prevProc;
        int prevPid;
        lock (_procLock)
        {
            prevCts = _activeCts;
            prevJob = _activeJob;
            prevProc = _activeProcess;
            prevPid = _activePid;
            _activeCts = linkedCts;
            _activeJob = null;
            _activeProcess = null;
            _activePid = 0;
        }

        // Batalkan proses sebelumnya di luar _procLock agar tidak menahan lock saat kill
        try { prevCts?.Cancel(); } catch { }
        TerminateProcessGroup(prevJob, prevProc, prevPid, waitForExit: false);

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
        var pid = 0;
        WindowsProcessJob? job = null;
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
                try { pid = proc.Id; } catch { }

                // Masukkan proses ke Windows Job Object agar seluruh child/grandchild server (mis. npm -> node) ikut mati saat Stop
                job = WindowsProcessJob.TryCreate();
                if (job is not null && !job.TryAssign(proc))
                {
                    job.Dispose();
                    job = null;
                }

                // Set _activeProcess hanya SETELAH proc.Start() berhasil agar IsRunning tidak melempar InvalidOperationException
                bool cancelledDuringStart;
                lock (_procLock)
                {
                    cancelledDuringStart = linkedCts.IsCancellationRequested || !ReferenceEquals(_activeCts, linkedCts);
                    if (!cancelledDuringStart)
                    {
                        _activeProcess = proc;
                        _activePid = pid;
                        _activeJob = job;
                    }
                }

                if (cancelledDuringStart)
                {
                    wasCancelled = true;
                    TerminateProcessGroup(job, proc, pid, waitForExit: true);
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

                        if (linkedCts.IsCancellationRequested)
                        {
                            // Antisipasi race ketika TerminateJobObject mematikan proses sesaat sebelum WaitForExitAsync melempar cancel
                            wasCancelled = true;
                            TerminateProcessGroup(job, proc, pid, waitForExit: false);
                            TryCancelAsyncReads(proc, !stdoutEof.Task.IsCompleted, !stderrEof.Task.IsCompleted);
                        }
                        else
                        {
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
                    }
                    catch (OperationCanceledException)
                    {
                        wasCancelled = true;
                        TerminateProcessGroup(job, proc, pid, waitForExit: true);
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
            // Pastikan Job Object ditutup & seluruh proses turunan dihentikan
            job?.TerminateAndClose();
            lock (_procLock)
            {
                if (ReferenceEquals(_activeProcess, proc))
                {
                    _activeProcess = null;
                    _activePid = 0;
                }
                if (ReferenceEquals(_activeJob, job))
                {
                    _activeJob = null;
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
        WindowsProcessJob? job;
        Process? proc;
        int pid;
        lock (_procLock)
        {
            cts = _activeCts;
            job = _activeJob;
            proc = _activeProcess;
            pid = _activePid;
        }

        // Batalkan token LEBIH DULU agar RunCommandAsync selalu tahu exit disebabkan oleh Stop
        try { cts?.Cancel(); } catch { }
        TerminateProcessGroup(job, proc, pid, waitForExit: false);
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

    private static void TerminateProcessGroup(WindowsProcessJob? job, Process? proc, int pid, bool waitForExit)
    {
        // 1. Bunuh pohon proses berdasarkan PPID lebih dulu (menangkap child yang breakaway dari Job Object seperti Start-Process / npm)
        if (pid > 0)
        {
            TryTaskKillTree(pid);
        }

        // 2. Tutup Job Object agar seluruh proses yatim (orphan) di dalam job ikut berhenti
        job?.TerminateAndClose();

        // 3. Jaring pengaman terakhir untuk objek Process root
        if (proc is not null)
        {
            TryKillProcessTree(proc, waitForExit);
        }
    }

    private static void TryTaskKillTree(int pid)
    {
        try
        {
            var psi = new ProcessStartInfo("taskkill.exe")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("/PID");
            psi.ArgumentList.Add(pid.ToString());
            psi.ArgumentList.Add("/T");
            psi.ArgumentList.Add("/F");

            using var killer = Process.Start(psi);
            killer?.WaitForExit(2000);
        }
        catch { }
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

    // Wrapper Windows Job Object agar seluruh child/grandchild proses server berhenti tuntas saat Stop/exit
    private sealed class WindowsProcessJob : IDisposable
    {
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

        private IntPtr _handle;

        private WindowsProcessJob(IntPtr handle) => _handle = handle;

        public static WindowsProcessJob? TryCreate()
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            try
            {
                var handle = CreateJobObject(IntPtr.Zero, null);
                if (handle == IntPtr.Zero)
                {
                    return null;
                }

                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                    {
                        LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    }
                };

                var size = (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ref info, size))
                {
                    CloseHandle(handle);
                    return null;
                }

                return new WindowsProcessJob(handle);
            }
            catch
            {
                return null;
            }
        }

        public bool TryAssign(Process proc)
        {
            var handle = Volatile.Read(ref _handle);
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return AssignProcessToJobObject(handle, proc.Handle);
            }
            catch
            {
                return false;
            }
        }

        public bool TerminateAndClose()
        {
            var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            var terminated = false;
            try
            {
                terminated = TerminateJobObject(handle, 1);
            }
            catch { }
            finally
            {
                try { CloseHandle(handle); } catch { }
            }
            return terminated;
        }

        public void Dispose() => TerminateAndClose();

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(
            IntPtr hJob,
            int jobObjectInfoClass,
            ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
            uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
    }

    public void Dispose()
    {
        CancelRunning();
    }
}
