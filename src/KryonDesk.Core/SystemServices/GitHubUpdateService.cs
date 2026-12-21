using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;

namespace KryonDesk.Core.SystemServices;

// Pengecekan, unduh, verifikasi SHA-256, dan restart atomic update portable via GitHub Releases
public sealed class GitHubUpdateService
{
    public const string RepoOwner = "aozora-kenzu";
    public const string RepoName = "KryonDesk";
    public static string CurrentVersion { get; } = ResolveCurrentVersion();

    internal static string ResolveCurrentVersion()
    {
        var entry = Assembly.GetEntryAssembly();
        var asm = entry?.GetName().Name?.StartsWith("KryonDesk", StringComparison.OrdinalIgnoreCase) == true
            ? entry
            : typeof(GitHubUpdateService).Assembly;

        var infoVersion = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            return ExtractCleanVersion(infoVersion);
        }

        var v = asm.GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.0.0";
    }

    internal static string ExtractCleanVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "1.0.0";
        }

        var cleaned = raw.Trim().TrimStart('v', 'V');
        var plusIdx = cleaned.IndexOf('+');
        if (plusIdx >= 0)
        {
            cleaned = cleaned[..plusIdx];
        }
        return string.IsNullOrWhiteSpace(cleaned) ? "1.0.0" : cleaned;
    }

    private readonly HttpClient _http;
    private readonly PortablePaths _paths;
    private readonly AppLogService _log;

    public GitHubUpdateService(HttpClient http, PortablePaths paths, AppLogService log)
    {
        _http = http;
        _paths = paths;
        _log = log;
    }

    public async Task<UpdateInfo> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        var url = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", $"KryonDesk/{CurrentVersion}");
        req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            return new UpdateInfo
            {
                IsUpdateAvailable = false,
                CurrentVersion = CurrentVersion,
                LatestVersion = CurrentVersion,
                ReleaseTitle = $"Unable to check updates (HTTP {(int)resp.StatusCode})"
            };
        }

        var json = await resp.Content.ReadAsStringAsync(ct);
        var root = JsonNode.Parse(json);
        var tag = root?["tag_name"]?.GetValue<string>()?.Trim() ?? CurrentVersion;
        var latest = tag.TrimStart('v', 'V');

        var exeUrl = string.Empty;
        var shaUrl = string.Empty;
        if (root?["assets"] is JsonArray assets)
        {
            foreach (var asset in assets)
            {
                var name = asset?["name"]?.GetValue<string>() ?? string.Empty;
                var dl = asset?["browser_download_url"]?.GetValue<string>() ?? string.Empty;
                if (name.Equals("KryonDesk.exe", StringComparison.OrdinalIgnoreCase))
                {
                    exeUrl = dl;
                }
                else if (name.Equals("KryonDesk.exe.sha256", StringComparison.OrdinalIgnoreCase))
                {
                    shaUrl = dl;
                }
            }
        }

        var info = new UpdateInfo
        {
            CurrentVersion = CurrentVersion,
            LatestVersion = latest,
            IsUpdateAvailable = CompareSemVer(latest, CurrentVersion) > 0,
            ReleaseTitle = root?["name"]?.GetValue<string>() ?? $"KryonDesk v{latest}",
            ReleaseNotes = root?["body"]?.GetValue<string>() ?? string.Empty,
            ReleasePageUrl = root?["html_url"]?.GetValue<string>() ?? $"https://github.com/{RepoOwner}/{RepoName}/releases",
            ExeDownloadUrl = exeUrl,
            Sha256DownloadUrl = shaUrl
        };

        _log.Info("Updater", $"Update check complete: current={CurrentVersion}, latest={latest}, available={info.IsUpdateAvailable}");
        return info;
    }

    public async Task<(bool Success, string Message, string? ScriptPath)> DownloadAndPrepareUpdateAsync(
        UpdateInfo info,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.ExeDownloadUrl))
        {
            return (false, "No KryonDesk.exe asset found in the latest release.", null);
        }

        if (string.IsNullOrWhiteSpace(info.Sha256DownloadUrl))
        {
            return (false, "Release is missing KryonDesk.exe.sha256 checksum asset. Update aborted for security.", null);
        }

        _paths.EnsureDirectories();
        var stagedExe = Path.Combine(_paths.UpdatesDirectory, $"KryonDesk-{info.LatestVersion}.exe.new");

        progress?.Report("Downloading release binary...");
        using (var resp = await _http.GetAsync(info.ExeDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(stagedExe);
            await src.CopyToAsync(dst, ct);
        }

        progress?.Report("Verifying SHA-256 checksum...");
        var shaText = await _http.GetStringAsync(info.Sha256DownloadUrl, ct);
        var expected = ParseSha256(shaText);
        if (string.IsNullOrWhiteSpace(expected))
        {
            try { File.Delete(stagedExe); } catch { }
            return (false, "Invalid SHA-256 checksum file format. Update aborted for security.", null);
        }

        var actual = await ComputeSha256Async(stagedExe, ct);
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(stagedExe); } catch { }
            return (false, $"SHA-256 mismatch. Expected {expected}, got {actual}.", null);
        }

        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
        {
            return (false, "Cannot locate running executable path.", null);
        }

        var backupExe = currentExe + ".bak";
        var scriptPath = Path.Combine(_paths.UpdatesDirectory, "apply-update.ps1");
        var pid = Environment.ProcessId;

        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $targetPid = {{pid}}
            $currentExe = '{{currentExe.Replace("'", "''")}}'
            $stagedExe = '{{stagedExe.Replace("'", "''")}}'
            $backupExe = '{{backupExe.Replace("'", "''")}}'

            try {
                Wait-Process -Id $targetPid -Timeout 30 -ErrorAction SilentlyContinue
            } catch { }
            Start-Sleep -Milliseconds 600

            try {
                if (Test-Path $backupExe) { Remove-Item $backupExe -Force -ErrorAction SilentlyContinue }
                Move-Item -Path $currentExe -Destination $backupExe -Force
                Move-Item -Path $stagedExe -Destination $currentExe -Force
                Start-Process -FilePath $currentExe
                Start-Sleep -Milliseconds 1500
                if (Test-Path $backupExe) { Remove-Item $backupExe -Force -ErrorAction SilentlyContinue }
            } catch {
                if ((Test-Path $backupExe) -and -not (Test-Path $currentExe)) {
                    Move-Item -Path $backupExe -Destination $currentExe -Force
                }
                Start-Process -FilePath $currentExe
            } finally {
                if ($PSCommandPath -and (Test-Path $PSCommandPath)) {
                    Remove-Item $PSCommandPath -Force -ErrorAction SilentlyContinue
                }
            }
            """;

        await File.WriteAllTextAsync(scriptPath, script, Encoding.ASCII, ct);
        return (true, "Update staged and verified. Ready to restart.", scriptPath);
    }

    // Bersihkan file cadangan .bak dan installer sementara sisa update sebelumnya agar folder portable tetap bersih
    public static void CleanupLeftoverBackups(string? processPath = null, string? updatesDirectory = null)
    {
        var exePath = string.IsNullOrWhiteSpace(processPath) ? Environment.ProcessPath : processPath;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var backupPath = exePath + ".bak";
            if (File.Exists(backupPath))
            {
                try { File.Delete(backupPath); } catch { }
            }
        }

        if (!string.IsNullOrWhiteSpace(updatesDirectory) && Directory.Exists(updatesDirectory))
        {
            var cutoffUtc = DateTime.UtcNow.AddMinutes(-2);
            try
            {
                foreach (var file in Directory.EnumerateFiles(updatesDirectory))
                {
                    var name = Path.GetFileName(file);
                    var isTempUpdaterArtifact = name.Equals("apply-update.ps1", StringComparison.OrdinalIgnoreCase)
                                                || (name.StartsWith("KryonDesk-update-", StringComparison.OrdinalIgnoreCase)
                                                    && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
                    if (isTempUpdaterArtifact && File.GetLastWriteTimeUtc(file) < cutoffUtc)
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch { }
        }
    }

    public static void LaunchUpdaterScript(string scriptPath)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        Process.Start(psi);
    }

    public static int CompareSemVer(string a, string b)
    {
        var pa = ParseVersionParts(a);
        var pb = ParseVersionParts(b);
        for (var i = 0; i < 3; i++)
        {
            var cmp = pa[i].CompareTo(pb[i]);
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    public static string ParseSha256(string shaFileContent)
    {
        if (string.IsNullOrWhiteSpace(shaFileContent)) return string.Empty;
        var token = shaFileContent.Trim().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return token?.Trim().ToLowerInvariant() ?? string.Empty;
    }

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static int[] ParseVersionParts(string version)
    {
        var clean = version.Trim().TrimStart('v', 'V').Split('-')[0];
        var parts = clean.Split('.');
        var result = new int[3];
        for (var i = 0; i < 3 && i < parts.Length; i++)
        {
            int.TryParse(parts[i], out result[i]);
        }
        return result;
    }
}
