using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KryonDesk.Core.Agy;
using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.Core.Copilot;

// Pengelola biner portable GitHub Copilot CLI (data/bin/copilot.exe) dengan verifikasi SHA256SUMS.txt
public sealed partial class CopilotCliBinaryService
{
    private const string RepoOwner = "github";
    private const string RepoName = "copilot-cli";

    private readonly PortablePaths _paths;
    private readonly AppLogService _log;
    private readonly HttpClient _http;

    public CopilotCliBinaryService(PortablePaths paths, AppLogService log, HttpClient http)
    {
        _paths = paths;
        _log = log;
        _http = http;
    }

    public async Task<CopilotBinaryStatus> DetectAsync(CancellationToken ct = default)
    {
        _paths.EnsureDirectories();
        var candidates = new List<(string Path, bool IsPortable)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (File.Exists(_paths.PortableCopilotExecutablePath) && seen.Add(_paths.PortableCopilotExecutablePath))
        {
            candidates.Add((_paths.PortableCopilotExecutablePath, true));
        }

        foreach (var sys in FindOnPath(["copilot.exe", "copilot.cmd", "copilot.bat"]))
        {
            if (File.Exists(sys) && seen.Add(sys))
            {
                candidates.Add((sys, false));
            }
        }

        foreach (var c in candidates)
        {
            var (code, stdout, _) = await RunQuickAsync(c.Path, "--version", ct);
            if (code == 0 && !string.IsNullOrWhiteSpace(stdout))
            {
                return new CopilotBinaryStatus
                {
                    IsInstalled = true,
                    IsPortable = c.IsPortable,
                    ExecutablePath = c.Path,
                    Version = ExtractVersion(stdout),
                    SourceLabel = c.IsPortable ? "Portable (data/bin/copilot.exe)" : "System PATH"
                };
            }
        }

        return new CopilotBinaryStatus
        {
            IsInstalled = false,
            DiagnosticMessage = "GitHub Copilot CLI not found. Click Install in Settings -> Accounts to download portable copilot.exe into data/bin/."
        };
    }

    public async Task<(bool Success, string LatestVersion, string Error)> CheckLatestReleaseVersionAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest");
            req.Headers.TryAddWithoutValidation("User-Agent", $"KryonDesk/{GitHubUpdateService.CurrentVersion}");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.TryGetProperty("tag_name", out var tagEl)
                ? tagEl.GetString() ?? string.Empty
                : string.Empty;
            var latest = ExtractVersion(tag);
            if (string.IsNullOrWhiteSpace(latest))
            {
                return (false, string.Empty, "Latest release version not found.");
            }
            return (true, latest, string.Empty);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, string.Empty, ex.Message);
        }
    }

    public static bool IsNewerVersion(string? latestVersion, string? installedVersion)
    {
        if (string.IsNullOrWhiteSpace(latestVersion) || string.IsNullOrWhiteSpace(installedVersion))
        {
            return false;
        }
        return GitHubUpdateService.CompareSemVer(latestVersion, installedVersion) > 0;
    }

    public bool IsDirectoryInWindowsPath(string? executableOrDirPath = null)
    {
        var targetDir = ResolveTargetPathDirectory(executableOrDirPath);
        if (string.IsNullOrWhiteSpace(targetDir)) return false;

        try
        {
            var userPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User);
            if (AgyCliBinaryService.PathContainsDirectory(userPath, targetDir)) return true;

            var machinePath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine);
            if (AgyCliBinaryService.PathContainsDirectory(machinePath, targetDir)) return true;
        }
        catch { }

        return false;
    }

    public (bool Success, string Message) AddToUserPath(string? executableOrDirPath = null)
    {
        var targetDir = ResolveTargetPathDirectory(executableOrDirPath);
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
        {
            return (false, "Cannot locate Copilot CLI directory to add to PATH.");
        }

        if (IsDirectoryInWindowsPath(targetDir))
        {
            return (true, $"Copilot CLI directory is already in Windows PATH ({targetDir}).");
        }

        try
        {
            var currentUserPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User);
            var updatedUserPath = AgyCliBinaryService.AppendDirectoryToPath(currentUserPath, targetDir);
            Environment.SetEnvironmentVariable("PATH", updatedUserPath, EnvironmentVariableTarget.User);

            var currentProcPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process);
            var updatedProcPath = AgyCliBinaryService.AppendDirectoryToPath(currentProcPath, targetDir);
            if (!string.Equals(currentProcPath, updatedProcPath, StringComparison.Ordinal))
            {
                Environment.SetEnvironmentVariable("PATH", updatedProcPath, EnvironmentVariableTarget.Process);
            }

            _log.Info("Copilot", $"Added '{targetDir}' to Windows User PATH.");
            return (true, $"Added '{targetDir}' to Windows User PATH. Open a new terminal to run `copilot`.");
        }
        catch (Exception ex)
        {
            _log.Error("Copilot", $"Failed to add '{targetDir}' to Windows User PATH", ex);
            return (false, $"Failed to add to PATH: {ex.Message}");
        }
    }

    private string ResolveTargetPathDirectory(string? executableOrDirPath)
    {
        if (string.IsNullOrWhiteSpace(executableOrDirPath))
        {
            return _paths.BinDirectory;
        }

        var trimmed = executableOrDirPath.Trim().Trim('"');
        if (File.Exists(trimmed) ||
            trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetDirectoryName(trimmed) ?? _paths.BinDirectory;
        }

        return trimmed;
    }

    public async Task<(bool Success, string Message, CopilotBinaryStatus Status)> InstallOrUpdatePortableAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        _paths.EnsureDirectories();
        var tempDir = Path.Combine(_paths.BinDirectory, $".tmp-{Guid.NewGuid():N}");

        try
        {
            progress?.Report("Checking latest github/copilot-cli release...");
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest");
            req.Headers.TryAddWithoutValidation("User-Agent", "KryonDesk/1.0");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
            var assetName = string.Empty;
            var downloadUrl = string.Empty;
            var checksumsUrl = string.Empty;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    var url = a.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;

                    if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
                        (name.Contains("sha256", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
                    {
                        checksumsUrl = url;
                    }
                    else if (name.Equals("copilot-win32-x64.zip", StringComparison.OrdinalIgnoreCase))
                    {
                        assetName = name;
                        downloadUrl = url;
                    }
                    else if (string.IsNullOrWhiteSpace(downloadUrl) &&
                             (name.Contains("win32-x64", StringComparison.OrdinalIgnoreCase) ||
                              name.Contains("windows-x64", StringComparison.OrdinalIgnoreCase) ||
                              name.Contains("win-x64", StringComparison.OrdinalIgnoreCase)) &&
                             (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                              name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
                    {
                        assetName = name;
                        downloadUrl = url;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(downloadUrl))
            {
                return (false, "No compatible Windows x64 asset found in github/copilot-cli releases.", await DetectAsync(ct));
            }

            if (string.IsNullOrWhiteSpace(checksumsUrl))
            {
                return (false, "Release is missing SHA256SUMS.txt. Aborting install for security.", await DetectAsync(ct));
            }

            Directory.CreateDirectory(tempDir);
            var archivePath = Path.Combine(tempDir, Path.GetFileName(assetName));

            progress?.Report($"Downloading {assetName} ({tag})...");
            using (var dlResp = await _http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                dlResp.EnsureSuccessStatusCode();
                await using var src = await dlResp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(archivePath);
                await src.CopyToAsync(dst, ct);
            }

            progress?.Report("Verifying SHA-256 checksum...");
            var computed = await ComputeSha256Async(archivePath, ct);
            using var sumsReq = new HttpRequestMessage(HttpMethod.Get, checksumsUrl);
            sumsReq.Headers.TryAddWithoutValidation("User-Agent", "KryonDesk/1.0");
            using var sumsResp = await _http.SendAsync(sumsReq, ct);
            sumsResp.EnsureSuccessStatusCode();
            var sumsText = await sumsResp.Content.ReadAsStringAsync(ct);
            var expected = ParseSha256FromSums(sumsText, Path.GetFileName(assetName));

            if (string.IsNullOrWhiteSpace(expected) || !string.Equals(expected, computed, StringComparison.OrdinalIgnoreCase))
            {
                return (false, "SHA-256 checksum verification failed. Installation aborted.", await DetectAsync(ct));
            }

            progress?.Report("Extracting portable copilot.exe...");
            var stagedExe = Path.Combine(tempDir, "copilot.staged.exe");
            if (assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(archivePath);
                var entry = zip.Entries.FirstOrDefault(e => e.Name.Equals("copilot.exe", StringComparison.OrdinalIgnoreCase));
                if (entry is null)
                {
                    return (false, "Archive does not contain copilot.exe.", await DetectAsync(ct));
                }
                entry.ExtractToFile(stagedExe, overwrite: true);
            }
            else
            {
                File.Copy(archivePath, stagedExe, overwrite: true);
            }

            var target = _paths.PortableCopilotExecutablePath;
            var backup = target + ".old";
            var hadOld = false;
            if (File.Exists(target))
            {
                File.Move(target, backup, overwrite: true);
                hadOld = true;
            }
            try
            {
                File.Move(stagedExe, target, overwrite: true);
            }
            catch
            {
                if (hadOld && !File.Exists(target)) File.Move(backup, target, overwrite: true);
                throw;
            }
            if (hadOld)
            {
                try { File.Delete(backup); } catch { }
            }

            var status = await DetectAsync(ct);
            _log.Info("Copilot", $"Installed portable Copilot CLI {status.Version} (SHA-256 verified).");
            return (true, $"Installed Copilot CLI {status.Version} (SHA-256 verified).", status);
        }
        catch (OperationCanceledException)
        {
            // Gunakan CancellationToken.None agar status biner yang sudah terpasang tidak keliru dilaporkan hilang saat dibatalkan
            return (false, "Copilot CLI installation cancelled.", await DetectAsync(CancellationToken.None));
        }
        catch (Exception ex)
        {
            _log.Error("Copilot", "Failed to install portable Copilot CLI", ex);
            return (false, ex.Message, await DetectAsync(ct.IsCancellationRequested ? CancellationToken.None : ct));
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    internal static string? ParseSha256FromSums(string sumsText, string assetName)
    {
        if (string.IsNullOrWhiteSpace(sumsText) || string.IsNullOrWhiteSpace(assetName)) return null;
        foreach (var rawLine in sumsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var filePart = parts[^1].TrimStart('*').Replace('\\', '/');
            if (Path.GetFileName(filePart).Equals(assetName, StringComparison.OrdinalIgnoreCase) && parts[0].Length == 64)
            {
                return parts[0].ToLowerInvariant();
            }
        }
        return null;
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static List<string> FindOnPath(string[] names)
    {
        var results = new List<string>();
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                var full = Path.Combine(dir, name);
                if (File.Exists(full)) results.Add(full);
            }
        }
        return results;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunQuickAsync(string exe, string args, CancellationToken ct)
    {
        try
        {
            var isBatch = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
            var psi = new ProcessStartInfo(isBatch ? "cmd.exe" : exe)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            if (isBatch)
            {
                psi.Arguments = AgyAcpClient.BuildCmdBatchArguments(exe, [args]);
            }
            else
            {
                psi.ArgumentList.Add(args);
            }

            using var proc = Process.Start(psi);
            if (proc is null) return (-1, string.Empty, string.Empty);
            try { proc.StandardInput.Close(); } catch { }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            using var killReg = timeoutCts.Token.Register(() =>
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                    }
                }
                catch { }
            });

            try
            {
                // Baca stdout dan stderr secara paralel sebelum WaitForExitAsync agar buffer pipe tidak deadlock
                var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                await proc.WaitForExitAsync(timeoutCts.Token);
                return (proc.ExitCode, await stdoutTask, await stderrTask);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                    }
                }
                catch { }
                return (-1, string.Empty, "Command timed out or was cancelled.");
            }
        }
        catch (OperationCanceledException)
        {
            return (-1, string.Empty, "Command timed out or was cancelled.");
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }
    }

    private static string ExtractVersion(string stdout)
    {
        var m = VersionRegex().Match(stdout);
        return m.Success ? m.Value : stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
    }

    [GeneratedRegex(@"\d+\.\d+\.\d+(?:[-+][A-Za-z0-9.]+)?")]
    private static partial Regex VersionRegex();
}
