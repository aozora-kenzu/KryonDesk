using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.Core.Agy;

// Pengelola biner Antigravity CLI (agy.exe) & multi-akun Google terisolasi di data/accounts/agy/<accountId>/.gemini/
public sealed partial class AgyCliBinaryService
{
    private const string OfficialManifestBaseUrl = "https://antigravity-cli-auto-updater-974169037036.us-central1.run.app";

    private readonly PortablePaths _paths;
    private readonly AppLogService _log;
    private readonly HttpClient _http;

    public PortablePaths Paths => _paths;

    public AgyCliBinaryService(PortablePaths paths, AppLogService log, HttpClient http)
    {
        _paths = paths;
        _log = log;
        _http = http;
    }

    public static string GetDefaultWindowsSystemExecutablePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? string.Empty
            : Path.Combine(localAppData, "agy", "bin", "agy.exe");
    }

    public async Task<AgyBinaryStatus> DetectAsync(string? customExecutablePath = null, CancellationToken ct = default)
    {
        _paths.EnsureDirectories();
        var candidates = new List<(string Path, bool IsPortable, string Source)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? path, bool isPortable, string source)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var trimmed = path.Trim().Trim('"');
            if (File.Exists(trimmed) && seen.Add(trimmed))
            {
                candidates.Add((trimmed, isPortable, source));
            }
        }

        // Urutan prioritas: custom path user -> portable data/bin/agy.exe -> installer resmi Windows -> PATH sistem
        AddCandidate(customExecutablePath, false, "Custom Path");
        AddCandidate(_paths.PortableAgyExecutablePath, true, "Portable (data/bin/agy.exe)");
        AddCandidate(GetDefaultWindowsSystemExecutablePath(), false, "Windows Install (%LOCALAPPDATA%\\agy\\bin)");

        foreach (var sys in FindOnPath(["agy.exe", "agy.cmd", "agy.bat"]))
        {
            AddCandidate(sys, false, "System PATH");
        }

        foreach (var c in candidates)
        {
            var (code, stdout, stderr) = await RunQuickAsync(c.Path, ["--version"], timeoutSeconds: 8, ct);
            var combined = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
            if (code == 0 && !string.IsNullOrWhiteSpace(combined))
            {
                return new AgyBinaryStatus
                {
                    IsInstalled = true,
                    IsPortable = c.IsPortable,
                    ExecutablePath = c.Path,
                    Version = ExtractVersion(combined),
                    SourceLabel = c.Source
                };
            }
        }

        return new AgyBinaryStatus
        {
            IsInstalled = false,
            DiagnosticMessage = "Antigravity CLI (agy) is not installed on Windows. Click Install in Settings -> Accounts to download and verify agy.exe automatically."
        };
    }

    public async Task<(bool Success, string Message, AgyBinaryStatus Status)> InstallOrUpdateAsync(
        bool installPortable = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        _paths.EnsureDirectories();
        var platform = RuntimeInformation.OSArchitecture == Architecture.Arm64
            ? "windows_arm64"
            : "windows_amd64";

        var manifestUrl = $"{OfficialManifestBaseUrl}/manifests/{platform}.json";
        var targetExe = installPortable
            ? _paths.PortableAgyExecutablePath
            : GetDefaultWindowsSystemExecutablePath();

        if (string.IsNullOrWhiteSpace(targetExe))
        {
            return (false, "Cannot determine installation target directory on this machine.", await DetectAsync(null, ct));
        }

        var targetDir = Path.GetDirectoryName(targetExe)!;
        Directory.CreateDirectory(targetDir);
        var tempDir = Path.Combine(targetDir, $".tmp-agy-{Guid.NewGuid():N}");

        try
        {
            progress?.Report($"Fetching official Antigravity CLI manifest ({platform})...");
            using var req = new HttpRequestMessage(HttpMethod.Get, manifestUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", $"KryonDesk/{GitHubUpdateService.CurrentVersion}");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");

            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct);

            var parsed = ParseOfficialManifest(json);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Value.DownloadUrl) || string.IsNullOrWhiteSpace(parsed.Value.Sha512))
            {
                return (false, "Official Antigravity CLI manifest is missing download URL or SHA-512 checksum.", await DetectAsync(null, ct));
            }

            Directory.CreateDirectory(tempDir);
            var stagedExe = Path.Combine(tempDir, "agy.staged.exe");

            progress?.Report($"Downloading Antigravity CLI {parsed.Value.Version}...");
            using (var dlResp = await _http.GetAsync(parsed.Value.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                dlResp.EnsureSuccessStatusCode();
                var totalBytes = dlResp.Content.Headers.ContentLength;
                await using var src = await dlResp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(stagedExe);

                var buffer = new byte[81920];
                long readTotal = 0;
                int read;
                int lastPercent = -1;
                while ((read = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                    readTotal += read;
                    if (totalBytes is > 0)
                    {
                        var pct = (int)Math.Clamp((readTotal * 100L) / totalBytes.Value, 0, 100);
                        if (pct >= lastPercent + 10 || pct == 100)
                        {
                            lastPercent = pct;
                            progress?.Report($"Downloading Antigravity CLI {parsed.Value.Version}... {pct}%");
                        }
                    }
                }
            }

            progress?.Report("Verifying SHA-512 checksum...");
            var computedSha512 = await ComputeSha512Async(stagedExe, ct);
            if (!string.Equals(computedSha512, parsed.Value.Sha512, StringComparison.OrdinalIgnoreCase))
            {
                return (false, "SHA-512 checksum verification failed. Installation aborted for security.", await DetectAsync(null, ct));
            }

            progress?.Report($"Installing agy.exe to {(installPortable ? "data/bin/" : targetDir)}...");
            Directory.CreateDirectory(targetDir);

            var backup = targetExe + ".old";
            var hadOld = false;
            if (File.Exists(targetExe))
            {
                File.Move(targetExe, backup, overwrite: true);
                hadOld = true;
            }

            try
            {
                File.Move(stagedExe, targetExe, overwrite: true);
            }
            catch
            {
                if (hadOld && File.Exists(backup))
                {
                    try { File.Move(backup, targetExe, overwrite: true); } catch { }
                }
                throw;
            }

            if (hadOld)
            {
                try { File.Delete(backup); } catch { }
            }

            var pathRegisterWarning = string.Empty;
            if (!installPortable)
            {
                progress?.Report("Registering Antigravity CLI in Windows user PATH...");
                var (instCode, _, instErr) = await RunQuickAsync(targetExe, ["install"], timeoutSeconds: 20, ct);
                if (instCode != 0)
                {
                    pathRegisterWarning = $" (PATH registration returned exit code {instCode})";
                    _log.Warn("AgyCLI", $"agy install returned exit code {instCode}: {instErr}");
                }
            }

            var status = await DetectAsync(installPortable ? null : targetExe, ct);
            if (!status.IsInstalled)
            {
                return (false, "Installed binary could not be verified via `agy --version`.", status);
            }
            var modeLabel = installPortable ? "portable data/bin/agy.exe" : targetExe;
            _log.Info("AgyCLI", $"Installed Antigravity CLI {status.Version} at {modeLabel} (SHA-512 verified).");
            return (true, $"Installed Antigravity CLI {status.Version} (SHA-512 verified){pathRegisterWarning}.", status);
        }
        catch (OperationCanceledException)
        {
            // Gunakan CancellationToken.None saat mengecek status akhir agar biner yang sudah terpasang tidak keliru dilaporkan hilang
            return (false, "Antigravity CLI installation cancelled.", await DetectAsync(null, CancellationToken.None));
        }
        catch (Exception ex)
        {
            _log.Error("AgyCLI", "Failed to install Antigravity CLI", ex);
            return (false, $"Failed to install Antigravity CLI: {ex.Message}", await DetectAsync(null, ct.IsCancellationRequested ? CancellationToken.None : ct));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch { }
        }
    }

    public async Task<(bool Success, string LatestVersion, string Error)> CheckLatestManifestVersionAsync(CancellationToken ct = default)
    {
        var platform = RuntimeInformation.OSArchitecture == Architecture.Arm64
            ? "windows_arm64"
            : "windows_amd64";
        var manifestUrl = $"{OfficialManifestBaseUrl}/manifests/{platform}.json";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, manifestUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", $"KryonDesk/{GitHubUpdateService.CurrentVersion}");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");

            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct);
            var parsed = ParseOfficialManifest(json);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Value.Version))
            {
                return (false, string.Empty, "Manifest version not found.");
            }
            return (true, parsed.Value.Version, string.Empty);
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

    internal static string NormalizeDirectoryForPathComparison(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return string.Empty;
        var trimmed = directory.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed)) return string.Empty;
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(trimmed);
            var full = Path.GetFullPath(expanded);
            var root = Path.GetPathRoot(full);
            return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
                ? full
                : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return trimmed.TrimEnd('\\', '/');
        }
    }

    internal static bool PathContainsDirectory(string? pathEnv, string? directory)
    {
        var target = NormalizeDirectoryForPathComparison(directory);
        if (string.IsNullOrEmpty(target) || string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        foreach (var entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = NormalizeDirectoryForPathComparison(entry);
            if (string.Equals(normalized, target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal static string AppendDirectoryToPath(string? currentPathEnv, string directory)
    {
        var cleanDir = NormalizeDirectoryForPathComparison(directory);
        if (string.IsNullOrEmpty(cleanDir))
        {
            return currentPathEnv ?? string.Empty;
        }

        if (PathContainsDirectory(currentPathEnv, cleanDir))
        {
            return currentPathEnv ?? string.Empty;
        }

        var existing = (currentPathEnv ?? string.Empty).Trim().TrimEnd(Path.PathSeparator);
        return string.IsNullOrEmpty(existing)
            ? cleanDir
            : $"{existing}{Path.PathSeparator}{cleanDir}";
    }

    public bool IsDirectoryInWindowsPath(string? executableOrDirPath = null)
    {
        var targetDir = ResolveTargetPathDirectory(executableOrDirPath);
        if (string.IsNullOrWhiteSpace(targetDir)) return false;

        try
        {
            var userPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User);
            if (PathContainsDirectory(userPath, targetDir)) return true;

            var machinePath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine);
            if (PathContainsDirectory(machinePath, targetDir)) return true;
        }
        catch { }

        return false;
    }

    public (bool Success, string Message) AddToUserPath(string? executableOrDirPath = null)
    {
        var targetDir = ResolveTargetPathDirectory(executableOrDirPath);
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
        {
            return (false, "Cannot locate Antigravity CLI directory to add to PATH.");
        }

        if (IsDirectoryInWindowsPath(targetDir))
        {
            return (true, $"Antigravity CLI directory is already in Windows PATH ({targetDir}).");
        }

        try
        {
            var currentUserPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User);
            var updatedUserPath = AppendDirectoryToPath(currentUserPath, targetDir);
            Environment.SetEnvironmentVariable("PATH", updatedUserPath, EnvironmentVariableTarget.User);

            var currentProcPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process);
            var updatedProcPath = AppendDirectoryToPath(currentProcPath, targetDir);
            if (!string.Equals(currentProcPath, updatedProcPath, StringComparison.Ordinal))
            {
                Environment.SetEnvironmentVariable("PATH", updatedProcPath, EnvironmentVariableTarget.Process);
            }

            _log.Info("AgyCLI", $"Added '{targetDir}' to Windows User PATH.");
            return (true, $"Added '{targetDir}' to Windows User PATH. Open a new terminal to run `agy`.");
        }
        catch (Exception ex)
        {
            _log.Error("AgyCLI", $"Failed to add '{targetDir}' to Windows User PATH", ex);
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

    public async Task<AgyAuthStatus> CheckAuthStatusAsync(
        string? accountId = null,
        string? customExecutablePath = null,
        CancellationToken ct = default)
    {
        var binary = await DetectAsync(customExecutablePath, ct);
        if (!binary.IsInstalled)
        {
            return new AgyAuthStatus
            {
                IsAuthenticated = false,
                AccountLabel = "Antigravity CLI not installed"
            };
        }

        var homeDir = EnsureAccountHomePrepared(_paths, accountId);
        var (code, stdout, stderr) = await RunQuickAsync(
            binary.ExecutablePath,
            ["login", "--status"],
            timeoutSeconds: 12,
            ct,
            isolatedHomeDir: homeDir);
        var raw = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
        return ParseLoginStatusOutput(code, raw);
    }

    public async Task<(bool Success, string Message, AgyAuthStatus AuthStatus)> StartBrowserLoginAsync(
        string? accountId = null,
        string? customExecutablePath = null,
        CancellationToken ct = default)
    {
        var binary = await DetectAsync(customExecutablePath, ct);
        if (!binary.IsInstalled)
        {
            return (false, binary.DiagnosticMessage, new AgyAuthStatus { IsAuthenticated = false });
        }

        var homeDir = EnsureAccountHomePrepared(_paths, accountId);
        var geminiDir = _paths.GetAgyAccountGeminiDirectory(accountId);
        _log.Info("AgyCLI", $"Launching isolated browser sign-in flow via `agy login` (account={accountId ?? "default"}, home={homeDir})...");
        var (code, stdout, stderr) = await RunQuickAsync(
            binary.ExecutablePath,
            ["login"],
            timeoutSeconds: 180,
            ct,
            isolatedHomeDir: homeDir);
        CleanupUnifiedSessionMarker(geminiDir);
        if (ct.IsCancellationRequested)
        {
            var cancelAuth = await CheckAuthStatusAsync(accountId, customExecutablePath, CancellationToken.None);
            return (false, "Sign-in cancelled.", cancelAuth);
        }
        var auth = await CheckAuthStatusAsync(accountId, customExecutablePath, ct);

        if (auth.IsAuthenticated)
        {
            var label = string.IsNullOrWhiteSpace(auth.AccountLabel) ? "Google Account" : auth.AccountLabel;
            _log.Info("AgyCLI", $"Authenticated isolated Antigravity CLI session ({accountId ?? "default"}) as {label}.");
            return (true, $"Signed in to Antigravity CLI ({label}) in isolated portable profile.", auth);
        }

        var errText = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        var summary = string.IsNullOrWhiteSpace(errText)
            ? $"Sign-in did not complete (exit code {code})."
            : errText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? $"Sign-in failed (exit code {code}).";
        return (false, summary, auth);
    }

    public async Task<(bool Success, string Message, AgyAuthStatus AuthStatus)> LogoutAsync(
        string? accountId = null,
        string? customExecutablePath = null,
        CancellationToken ct = default)
    {
        var binary = await DetectAsync(customExecutablePath, ct);
        if (!binary.IsInstalled)
        {
            return (false, binary.DiagnosticMessage, new AgyAuthStatus { IsAuthenticated = false });
        }

        var homeDir = EnsureAccountHomePrepared(_paths, accountId);
        var geminiDir = _paths.GetAgyAccountGeminiDirectory(accountId);
        _log.Info("AgyCLI", $"Signing out from isolated Antigravity CLI profile ({accountId ?? "default"})...");
        var (code, _, _) = await RunQuickAsync(
            binary.ExecutablePath,
            ["logout"],
            timeoutSeconds: 15,
            ct,
            isolatedHomeDir: homeDir);
        if (code != 0)
        {
            await RunQuickAsync(
                binary.ExecutablePath,
                ["-p", "/logout"],
                timeoutSeconds: 15,
                ct,
                isolatedHomeDir: homeDir);
        }

        CleanupPortableSessionTokens(geminiDir);

        var auth = await CheckAuthStatusAsync(
            accountId,
            customExecutablePath,
            ct.IsCancellationRequested ? CancellationToken.None : ct);
        if (auth.CheckFailed)
        {
            return (false, $"Could not verify sign-out status ({auth.AccountLabel}).", auth);
        }
        if (!auth.IsAuthenticated)
        {
            _log.Info("AgyCLI", $"Signed out from isolated Antigravity CLI profile ({accountId ?? "default"}).");
            return (true, "Signed out from this KryonDesk account profile. Other profiles and Antigravity App remain untouched.", auth);
        }

        return (false, "Could not confirm sign-out from Antigravity CLI.", auth);
    }

    public void DeleteAccountSessionDirectory(string? accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return;
        try
        {
            var dir = _paths.GetAgyAccountHomeDirectory(accountId);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _log.Warn("AgyCLI", $"Could not remove isolated folder for account '{accountId}': {ex.Message}");
        }
    }

    public async Task<(bool Success, string Message, List<string> Models)> TryListModelsCliAsync(
        string? accountId = null,
        string? customExecutablePath = null,
        CancellationToken ct = default)
    {
        var (ok, msg, entries) = await TryListModelEntriesCliAsync(accountId, customExecutablePath, ct);
        return (ok, msg, entries.Select(e => e.Id).ToList());
    }

    public async Task<(bool Success, string Message, List<(string Id, string DisplayName)> Models)> TryListModelEntriesCliAsync(
        string? accountId = null,
        string? customExecutablePath = null,
        CancellationToken ct = default)
    {
        var binary = await DetectAsync(customExecutablePath, ct);
        if (!binary.IsInstalled)
        {
            return (false, binary.DiagnosticMessage, []);
        }

        var homeDir = EnsureAccountHomePrepared(_paths, accountId);
        var (code, stdout, stderr) = await RunQuickAsync(
            binary.ExecutablePath,
            ["models"],
            timeoutSeconds: 15,
            ct,
            isolatedHomeDir: homeDir);
        if (code != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return (false, string.IsNullOrWhiteSpace(stderr) ? "agy models returned no output." : stderr.Trim(), []);
        }

        var parsed = ParseModelEntriesCliOutput(stdout);
        return (parsed.Count > 0, $"Found {parsed.Count} models via agy models.", parsed);
    }

    internal static (string Version, string DownloadUrl, string Sha512)? ParseOfficialManifest(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var version = root.TryGetProperty("version", out var vEl) && vEl.ValueKind == JsonValueKind.String
                ? vEl.GetString()?.Trim() ?? string.Empty
                : string.Empty;
            var url = root.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String
                ? uEl.GetString()?.Trim() ?? string.Empty
                : string.Empty;
            var sha512 = root.TryGetProperty("sha512", out var sEl) && sEl.ValueKind == JsonValueKind.String
                ? sEl.GetString()?.Trim().ToLowerInvariant() ?? string.Empty
                : string.Empty;

            if (string.IsNullOrWhiteSpace(url) || sha512.Length != 128)
            {
                return null;
            }

            return (version, url, sha512);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static AgyAuthStatus ParseLoginStatusOutput(int exitCode, string? output)
    {
        var raw = (output ?? string.Empty).Trim();
        var emailMatch = EmailRegex().Match(raw);
        var firstLine = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;

        if (exitCode == 0)
        {
            // Output kosong tidak boleh dianggap terautentikasi (mencegah false-positive)
            if (string.IsNullOrWhiteSpace(raw))
            {
                return new AgyAuthStatus
                {
                    IsAuthenticated = false,
                    CheckFailed = false,
                    AccountLabel = "Not signed in",
                    RawOutput = raw,
                    CheckedAt = DateTimeOffset.UtcNow
                };
            }

            var indicatesSignedOut =
                raw.Contains("not signed in", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("not logged in", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("logged out", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("signed out", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("unauthenticated", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("not authenticated", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("no active session", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("expired", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("login required", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("sign in", StringComparison.OrdinalIgnoreCase);

            if (indicatesSignedOut)
            {
                return new AgyAuthStatus
                {
                    IsAuthenticated = false,
                    CheckFailed = false,
                    AccountLabel = string.IsNullOrWhiteSpace(firstLine) ? "Not signed in" : firstLine,
                    RawOutput = raw,
                    CheckedAt = DateTimeOffset.UtcNow
                };
            }

            // Wajibkan indikator positif (alamat email atau frasa terautentikasi eksplisit)
            var hasPositiveIndicator =
                emailMatch.Success ||
                raw.Contains("signed in", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("logged in", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("authenticated", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("active session", StringComparison.OrdinalIgnoreCase);

            if (!hasPositiveIndicator)
            {
                return new AgyAuthStatus
                {
                    IsAuthenticated = false,
                    CheckFailed = false,
                    AccountLabel = string.IsNullOrWhiteSpace(firstLine) ? "Not signed in" : firstLine,
                    RawOutput = raw,
                    CheckedAt = DateTimeOffset.UtcNow
                };
            }

            var account = emailMatch.Success ? emailMatch.Value : firstLine;
            return new AgyAuthStatus
            {
                IsAuthenticated = true,
                AccountLabel = account,
                RawOutput = raw,
                CheckedAt = DateTimeOffset.UtcNow
            };
        }

        return new AgyAuthStatus
        {
            IsAuthenticated = false,
            CheckFailed = exitCode < 0,
            AccountLabel = string.IsNullOrWhiteSpace(firstLine)
                ? (exitCode < 0 ? "Status check failed" : "Not signed in")
                : firstLine,
            RawOutput = raw,
            CheckedAt = DateTimeOffset.UtcNow
        };
    }

    internal static List<string> ParseModelsCliOutput(string? stdout)
        => ParseModelEntriesCliOutput(stdout).Select(e => e.Id).ToList();

    internal static List<(string Id, string DisplayName)> ParseModelEntriesCliOutput(string? stdout)
    {
        var results = new List<(string Id, string DisplayName)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(stdout)) return results;

        var trimmed = stdout.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                ExtractModelEntriesFromJson(doc.RootElement, results, seen);
                if (results.Count > 0) return results;
            }
            catch { }
        }

        foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = AnsiRegex().Replace(rawLine, string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith("Available", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Model", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("---") ||
                line.StartsWith("===") ||
                line.StartsWith("Use ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            line = line.TrimStart('*', '-', '•', '>', ' ');
            string? token;
            var displayName = string.Empty;

            // Format standar `agy models` (TSV): "<modelId>\t<Display Name>"
            var tabIdx = line.IndexOf('\t');
            if (tabIdx > 0)
            {
                token = line[..tabIdx].Trim();
                var rest = line[(tabIdx + 1)..].Split('\t', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
                if (!string.IsNullOrWhiteSpace(rest))
                {
                    displayName = rest;
                }
            }
            else
            {
                token = line.Split([' ', '\t', '|'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            }

            if (!string.IsNullOrWhiteSpace(token) &&
                token.Length >= 3 &&
                token.Any(char.IsLetter) &&
                (token.Contains('-') || token.Contains('.') || token.Contains('/') || token.StartsWith("gemini", StringComparison.OrdinalIgnoreCase) || token.StartsWith("claude", StringComparison.OrdinalIgnoreCase) || token.StartsWith("gpt", StringComparison.OrdinalIgnoreCase)))
            {
                if (seen.Add(token))
                {
                    results.Add((token, displayName));
                }
            }
        }

        return results;
    }

    private static void ExtractModelEntriesFromJson(JsonElement el, List<(string Id, string DisplayName)> list, HashSet<string> seen)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(s) && seen.Add(s)) list.Add((s, string.Empty));
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    string? id = null;
                    foreach (var key in new[] { "id", "modelId", "value", "name" })
                    {
                        if (item.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                        {
                            var s = val.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(s))
                            {
                                id = s;
                                break;
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(id) && seen.Add(id))
                    {
                        var displayName = string.Empty;
                        foreach (var nameKey in new[] { "displayName", "name", "label" })
                        {
                            if (item.TryGetProperty(nameKey, out var nVal) && nVal.ValueKind == JsonValueKind.String)
                            {
                                var n = nVal.GetString()?.Trim();
                                if (!string.IsNullOrWhiteSpace(n) && !n.Equals(id, StringComparison.OrdinalIgnoreCase))
                                {
                                    displayName = n;
                                    break;
                                }
                            }
                        }
                        list.Add((id, displayName));
                    }
                }
            }
        }
        else if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in new[] { "models", "availableModels", "data", "items" })
            {
                if (el.TryGetProperty(prop, out var child))
                {
                    ExtractModelEntriesFromJson(child, list, seen);
                }
            }
        }
    }

    private static async Task<string> ComputeSha512Async(string filePath, CancellationToken ct)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA512.HashDataAsync(stream, ct);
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

    public static string EnsureAccountHomePrepared(PortablePaths paths, string? accountId)
    {
        paths.EnsureDirectories();
        var homeDir = paths.GetAgyAccountHomeDirectory(accountId);
        var geminiDir = paths.GetAgyAccountGeminiDirectory(accountId);
        Directory.CreateDirectory(Path.Combine(geminiDir, "antigravity-cli"));
        CleanupUnifiedSessionMarker(geminiDir);
        return homeDir;
    }

    internal static void CleanupUnifiedSessionMarker(string agyGeminiDir)
    {
        if (string.IsNullOrWhiteSpace(agyGeminiDir)) return;
        try
        {
            var marker = Path.Combine(agyGeminiDir, "antigravity-unified-session");
            if (File.Exists(marker))
            {
                File.Delete(marker);
            }
        }
        catch { }
    }

    internal static void CleanupPortableSessionTokens(string agyGeminiDir)
    {
        if (string.IsNullOrWhiteSpace(agyGeminiDir)) return;
        CleanupUnifiedSessionMarker(agyGeminiDir);
        var cliDir = Path.Combine(agyGeminiDir, "antigravity-cli");
        foreach (var name in new[] { "antigravity-oauth-token", "antigravity-oauth-token-unified" })
        {
            try
            {
                var p = Path.Combine(cliDir, name);
                if (File.Exists(p))
                {
                    File.Delete(p);
                }
            }
            catch { }
        }
    }

    internal static void ApplyPortableAuthEnvironment(ProcessStartInfo psi, string? isolatedHomeDir)
    {
        // Paksa penyimpanan token OAuth berbasis file per akun, matikan unified session & auto-update agar sepenuhnya dikendalikan KryonDesk
        psi.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"] = "1";
        psi.Environment["AGY_UNIFIED_LOGIN"] = "0";
        psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "1";
        psi.Environment.Remove("GEMINI_API_KEY");
        psi.Environment.Remove("GOOGLE_GEMINI_BASE_URL");

        if (!string.IsNullOrWhiteSpace(isolatedHomeDir))
        {
            var fullHome = Path.GetFullPath(isolatedHomeDir);
            Directory.CreateDirectory(Path.Combine(fullHome, ".gemini", "antigravity-cli"));
            psi.Environment["USERPROFILE"] = fullHome;
            psi.Environment["HOME"] = fullHome;
        }
    }

    internal static async Task<(int ExitCode, string StdOut, string StdErr)> RunQuickAsync(
        string exe,
        IEnumerable<string> args,
        int timeoutSeconds,
        CancellationToken ct,
        string? isolatedHomeDir = null)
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
            psi.Environment["NO_COLOR"] = "1";
            psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "1";
            if (!string.IsNullOrWhiteSpace(isolatedHomeDir))
            {
                ApplyPortableAuthEnvironment(psi, isolatedHomeDir);
            }

            var argsList = args as IReadOnlyList<string> ?? args.ToList();
            if (isBatch)
            {
                psi.Arguments = AgyAcpClient.BuildCmdBatchArguments(exe, argsList);
            }
            else
            {
                foreach (var a in argsList)
                {
                    psi.ArgumentList.Add(a);
                }
            }

            using var proc = Process.Start(psi);
            if (proc is null) return (-1, string.Empty, string.Empty);
            try { proc.StandardInput.Close(); } catch { }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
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

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiRegex();
}
