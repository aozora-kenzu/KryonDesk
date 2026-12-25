using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using KryonDesk.Core.Models;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace KryonDesk.Core.Agent;

// Kontrak internal untuk pooling SSH/SFTP agar WorkspaceTools dapat diuji secara deterministik
internal interface ISshSessionClient : IDisposable
{
    Task<(bool Handled, int ExitCode, string StdOut, string StdErr)> TryRunCommandAsync(
        SshHostConfig host,
        string command,
        CancellationToken ct = default);

    Task<(bool Handled, bool Exists, string Content, string Error)> TryReadFileAsync(
        SshHostConfig host,
        string remotePath,
        CancellationToken ct = default);

    Task<(bool Handled, string Error)> TryWriteFileAsync(
        SshHostConfig host,
        string remotePath,
        string content,
        CancellationToken ct = default);

    Task<(bool Handled, List<string> Items, string Error)> TryListDirectoryAsync(
        SshHostConfig host,
        string remotePath,
        CancellationToken ct = default);
}

// Entri direktori/file remote SFTP terstruktur untuk Side Panel File Browser
public sealed record RemoteDirectoryEntry(
    string Name,
    string FullPath,
    bool IsDirectory,
    long SizeBytes,
    DateTime LastWriteTimeUtc);

// Pool koneksi SSH & SFTP persisten berbasis SSH.NET (mengurangi handshake berulang tiap tool call)
public sealed class SshSessionPool : ISshSessionClient
{
    // Batas ukuran maksimum baca file remote untuk mencegah Out-Of-Memory DoS
    public const long MaxRemoteReadBytes = 10 * 1024 * 1024;

    private sealed class HostEntry : IDisposable
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public SshClient? Ssh { get; set; }
        public IDisposable[] SshResources { get; set; } = [];
        public SftpClient? Sftp { get; set; }
        public IDisposable[] SftpResources { get; set; } = [];

        public void ResetSsh()
        {
            try { Ssh?.Dispose(); } catch { }
            Ssh = null;
            DisposeResources(SshResources);
            SshResources = [];
        }

        public void ResetSftp()
        {
            try { Sftp?.Dispose(); } catch { }
            Sftp = null;
            DisposeResources(SftpResources);
            SftpResources = [];
        }

        private static void DisposeResources(IDisposable[] resources)
        {
            foreach (var res in resources)
            {
                try { res.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            ResetSsh();
            ResetSftp();
        }
    }

    private readonly ConcurrentDictionary<string, HostEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public async Task<(bool Handled, int ExitCode, string StdOut, string StdErr)> TryRunCommandAsync(
        SshHostConfig host,
        string command,
        CancellationToken ct = default)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(host.Host))
        {
            return (false, -1, string.Empty, string.Empty);
        }

        var keyPath = ResolveIdentityFile(host);
        if (keyPath is null)
        {
            return (false, -1, string.Empty, string.Empty);
        }

        var entry = _entries.GetOrAdd(BuildHostKey(host, keyPath), _ => new HostEntry());
        if (!await TryWaitGateAsync(entry, ct))
        {
            return (false, -1, string.Empty, string.Empty);
        }

        try
        {
            if (IsDisposed)
            {
                entry.ResetSsh();
                return (false, -1, string.Empty, string.Empty);
            }

            if (entry.Ssh is null || !entry.Ssh.IsConnected)
            {
                entry.ResetSsh();

                // Bangun ConnectionInfo & PrivateKeyFile hanya saat membuat koneksi baru
                var conn = BuildConnectionInfo(host, keyPath);
                if (conn is null)
                {
                    return (false, -1, string.Empty, string.Empty);
                }

                var ssh = new SshClient(conn.Value.ConnectionInfo);
                var effectivePort = host.Port is > 0 and <= 65535 ? host.Port : 22;
                ssh.HostKeyReceived += (_, e) =>
                {
                    e.CanTrust = VerifyKnownHostKey(host.Host.Trim(), effectivePort, e.HostKeyName, e.HostKey);
                };
                entry.Ssh = ssh;
                entry.SshResources = conn.Value.Resources;
                await entry.Ssh.ConnectAsync(ct);
            }

            var quotedDir = WorkspaceTools.QuotePosixRemotePath(host.DefaultRemotePath);
            var fullCmd = $"cd {quotedDir} && {command}";

            using var sshCmd = entry.Ssh.CreateCommand(fullCmd);
            sshCmd.CommandTimeout = TimeSpan.FromSeconds(120);
            // Daftarkan pembatalan agar CancellationToken benar-benar menghentikan perintah remote yang berjalan
            using var cancelReg = ct.Register(() =>
            {
                try { sshCmd.CancelAsync(); } catch { }
            });
            var result = await Task.Run(() => sshCmd.Execute(), ct);
            ct.ThrowIfCancellationRequested();
            return (true, sshCmd.ExitStatus ?? 0, result ?? string.Empty, sshCmd.Error ?? string.Empty);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (SshConnectionException ex) when (ex.Message.Contains("Key exchange", StringComparison.OrdinalIgnoreCase) ||
                                                ex.Message.Contains("Host key", StringComparison.OrdinalIgnoreCase))
        {
            entry.ResetSsh();
            return (true, -1, string.Empty, $"SSH host key verification failed for '{host.Host}'. Add the host to ~/.ssh/known_hosts first.");
        }
        catch
        {
            entry.ResetSsh();
            return (false, -1, string.Empty, string.Empty);
        }
        finally
        {
            ReleaseGateSafely(entry);
        }
    }

    public async Task<(bool Handled, bool Exists, string Content, string Error)> TryReadFileAsync(
        SshHostConfig host,
        string remotePath,
        CancellationToken ct = default)
    {
        if (!TryResolveRemotePathWithinBase(host.DefaultRemotePath, remotePath, allowBaseRoot: false, out var target, out var pathErr))
        {
            return (true, false, string.Empty, pathErr);
        }

        var sftpPrep = await AcquireSftpAsync(host, ct);
        if (sftpPrep is null) return (false, false, string.Empty, string.Empty);

        var (entry, sftp) = sftpPrep.Value;
        try
        {
            var exists = await Task.Run(() => sftp.Exists(target), ct);
            if (!exists)
            {
                return (true, false, string.Empty, string.Empty);
            }

            var attrs = await Task.Run(() => sftp.GetAttributes(target), ct);
            if (attrs.IsDirectory)
            {
                return (true, true, string.Empty, $"Remote path is a directory, not a file: {remotePath}");
            }
            if (attrs.Size > MaxRemoteReadBytes)
            {
                return (true, true, string.Empty,
                    $"Remote file exceeds maximum allowed read size ({MaxRemoteReadBytes / (1024 * 1024)} MB): {remotePath}");
            }

            var bytes = await Task.Run(() => ReadStreamBounded(sftp, target, MaxRemoteReadBytes, ct), ct);
            if (bytes is null)
            {
                return (true, true, string.Empty,
                    $"Remote file exceeds maximum allowed read size ({MaxRemoteReadBytes / (1024 * 1024)} MB): {remotePath}");
            }

            return (true, true, Encoding.UTF8.GetString(bytes), string.Empty);
        }
        catch (SftpPathNotFoundException)
        {
            return (true, false, string.Empty, string.Empty);
        }
        catch (OperationCanceledException)
        {
            entry.ResetSftp();
            throw;
        }
        catch (Exception ex)
        {
            if (IsSftpConnectionError(ex))
            {
                entry.ResetSftp();
            }
            // Jangan menganggap error izin/jaringan sebagai file belum ada
            return (true, true, string.Empty, ex.Message);
        }
        finally
        {
            ReleaseGateSafely(entry);
        }
    }

    public async Task<(bool Handled, string Error)> TryWriteFileAsync(
        SshHostConfig host,
        string remotePath,
        string content,
        CancellationToken ct = default)
    {
        if (!TryResolveRemotePathWithinBase(host.DefaultRemotePath, remotePath, allowBaseRoot: false, out var target, out var pathErr))
        {
            return (true, pathErr);
        }

        var sftpPrep = await AcquireSftpAsync(host, ct);
        if (sftpPrep is null) return (false, string.Empty);

        var (entry, sftp) = sftpPrep.Value;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            using var ms = new MemoryStream(bytes);
            await Task.Run(() => sftp.UploadFile(ms, target, canOverride: true), ct);
            return (true, string.Empty);
        }
        catch (OperationCanceledException)
        {
            entry.ResetSftp();
            throw;
        }
        catch (Exception ex)
        {
            if (IsSftpConnectionError(ex))
            {
                entry.ResetSftp();
            }
            return (true, ex.Message);
        }
        finally
        {
            ReleaseGateSafely(entry);
        }
    }

    public async Task<(bool Handled, List<string> Items, string Error)> TryListDirectoryAsync(
        SshHostConfig host,
        string remotePath,
        CancellationToken ct = default)
    {
        if (!TryResolveRemotePathWithinBase(host.DefaultRemotePath, remotePath, allowBaseRoot: true, out var target, out var pathErr))
        {
            return (true, [], pathErr);
        }

        var sftpPrep = await AcquireSftpAsync(host, ct);
        if (sftpPrep is null) return (false, [], string.Empty);

        var (entry, sftp) = sftpPrep.Value;
        try
        {
            var items = await Task.Run(() =>
                sftp.ListDirectory(target)
                    .Where(e => e.Name is not ("." or ".."))
                    .OrderByDescending(e => e.IsDirectory)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(e => e.IsDirectory ? $"[DIR]  {e.Name}" : $"[FILE] {e.Name} ({e.Length} bytes)")
                    .ToList(), ct);
            return (true, items, string.Empty);
        }
        catch (OperationCanceledException)
        {
            entry.ResetSftp();
            throw;
        }
        catch (Exception ex)
        {
            if (IsSftpConnectionError(ex))
            {
                entry.ResetSftp();
            }
            return (true, [], ex.Message);
        }
        finally
        {
            ReleaseGateSafely(entry);
        }
    }

    // Menggabungkan nama anak ke path direktori POSIX secara aman (tolak slash atau traversal '..')
    public static string CombineRemotePosixPath(string baseDir, string childName)
    {
        if (string.IsNullOrWhiteSpace(childName) ||
            childName is "." or ".." ||
            childName.Contains('/') ||
            childName.Contains('\\'))
        {
            throw new ArgumentException($"Invalid remote entry name: '{childName}'", nameof(childName));
        }

        var cleanBase = (baseDir ?? "/").Replace('\\', '/').Trim();
        if (string.IsNullOrEmpty(cleanBase) || cleanBase == "/")
        {
            return "/" + childName;
        }

        return cleanBase.TrimEnd('/') + "/" + childName;
    }

    // Menghitung folder induk di dalam batas DefaultRemotePath; mengembalikan null jika sudah berada di root
    public static string? GetRemoteParentPath(string? baseRoot, string? currentPath)
    {
        var normalizedBase = string.IsNullOrWhiteSpace(baseRoot) || baseRoot.Trim() == "~"
            ? "/"
            : baseRoot.Replace('\\', '/').Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(normalizedBase)) normalizedBase = "/";

        var normalizedCurrent = (currentPath ?? string.Empty).Replace('\\', '/').Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(normalizedCurrent)) normalizedCurrent = "/";

        if (normalizedCurrent.Equals(normalizedBase, StringComparison.Ordinal))
        {
            return null;
        }

        var lastSlash = normalizedCurrent.LastIndexOf('/');
        var parent = lastSlash <= 0 ? "/" : normalizedCurrent[..lastSlash];

        if (normalizedBase != "/" &&
            !parent.Equals(normalizedBase, StringComparison.Ordinal) &&
            !parent.StartsWith(normalizedBase + "/", StringComparison.Ordinal))
        {
            return null;
        }

        return parent;
    }

    public async Task<(bool Handled, string ResolvedPath, List<RemoteDirectoryEntry> Entries, string Error)> TryListDirectoryEntriesAsync(
        SshHostConfig host,
        string remotePath,
        CancellationToken ct = default)
    {
        if (!TryResolveRemotePathWithinBase(host.DefaultRemotePath, remotePath, allowBaseRoot: true, out var target, out var pathErr))
        {
            return (true, string.Empty, [], pathErr);
        }

        var sftpPrep = await AcquireSftpAsync(host, ct);
        if (sftpPrep is null) return (false, string.Empty, [], "SSH host is not configured or identity key is missing.");

        var (entry, sftp) = sftpPrep.Value;
        try
        {
            var resolvedTarget = target;
            if (target == "." || target.StartsWith("./", StringComparison.Ordinal))
            {
                var cwd = await Task.Run(() => sftp.WorkingDirectory, ct);
                resolvedTarget = target == "." ? cwd : cwd.TrimEnd('/') + "/" + target[2..];
            }

            var items = await Task.Run(() =>
                sftp.ListDirectory(target)
                    .Where(e => e.Name is not ("." or ".."))
                    .OrderByDescending(e => e.IsDirectory)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(e => new RemoteDirectoryEntry(
                        e.Name,
                        CombineRemotePosixPath(resolvedTarget, e.Name),
                        e.IsDirectory,
                        e.Length,
                        e.LastWriteTimeUtc))
                    .ToList(), ct);
            return (true, resolvedTarget, items, string.Empty);
        }
        catch (OperationCanceledException)
        {
            entry.ResetSftp();
            throw;
        }
        catch (Exception ex)
        {
            if (IsSftpConnectionError(ex))
            {
                entry.ResetSftp();
            }
            return (true, string.Empty, [], ex.Message);
        }
        finally
        {
            ReleaseGateSafely(entry);
        }
    }

    public async Task<(bool Handled, bool Exists, string Content, string StatusNote, bool IsBinary, string Error)> TryReadFilePreviewAsync(
        SshHostConfig host,
        string remotePath,
        CancellationToken ct = default)
    {
        if (!TryResolveRemotePathWithinBase(host.DefaultRemotePath, remotePath, allowBaseRoot: false, out var target, out var pathErr))
        {
            return (true, false, string.Empty, string.Empty, false, pathErr);
        }

        var sftpPrep = await AcquireSftpAsync(host, ct);
        if (sftpPrep is null) return (false, false, string.Empty, string.Empty, false, "SSH host is not configured or identity key is missing.");

        var (entry, sftp) = sftpPrep.Value;
        try
        {
            var exists = await Task.Run(() => sftp.Exists(target), ct);
            if (!exists)
            {
                return (true, false, string.Empty, "Remote file not found.", false, "Remote file not found.");
            }

            var attrs = await Task.Run(() => sftp.GetAttributes(target), ct);
            if (attrs.IsDirectory)
            {
                return (true, true, string.Empty, string.Empty, false, $"Remote path is a directory, not a file: {remotePath}");
            }

            var limit = LocalFilePreviewHelper.MaxPreviewBytes;
            var hostLabel = string.IsNullOrWhiteSpace(host.Name) ? host.Host : host.Name;
            var rawBytes = await Task.Run(() =>
            {
                using var stream = sftp.OpenRead(target);
                using var ms = new MemoryStream();
                var chunk = new byte[16 * 1024];
                var remaining = limit + 1;
                while (remaining > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var read = stream.Read(chunk, 0, Math.Min(chunk.Length, remaining));
                    if (read == 0) break;
                    ms.Write(chunk, 0, read);
                    remaining -= read;
                }
                return ms.ToArray();
            }, ct);

            var truncated = rawBytes.Length > limit || attrs.Size > limit;
            var effectiveLen = truncated ? Math.Min(rawBytes.Length, limit) : rawBytes.Length;

            var hasUtf16LeBom = effectiveLen >= 2 && rawBytes[0] == 0xFF && rawBytes[1] == 0xFE;
            var hasUtf16BeBom = effectiveLen >= 2 && rawBytes[0] == 0xFE && rawBytes[1] == 0xFF;
            var hasUtf8Bom = effectiveLen >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF;

            if (!hasUtf16LeBom && !hasUtf16BeBom && LocalFilePreviewHelper.IsBinaryBytes(rawBytes.AsSpan(0, effectiveLen)))
            {
                return (true, true, string.Empty, $"SSH ({hostLabel}) · Binary file ({LocalFilePreviewHelper.FormatFileSize(attrs.Size)})", true, string.Empty);
            }

            string text;
            if (hasUtf16LeBom)
                text = Encoding.Unicode.GetString(rawBytes, 2, Math.Max(0, effectiveLen - 2));
            else if (hasUtf16BeBom)
                text = Encoding.BigEndianUnicode.GetString(rawBytes, 2, Math.Max(0, effectiveLen - 2));
            else if (hasUtf8Bom)
                text = Encoding.UTF8.GetString(rawBytes, 3, Math.Max(0, effectiveLen - 3));
            else
                text = Encoding.UTF8.GetString(rawBytes, 0, effectiveLen);

            var status = LocalFilePreviewHelper.FormatPreviewStatus(text, attrs.Size, truncated, $"SSH ({hostLabel})");
            return (true, true, text, status, false, string.Empty);
        }
        catch (SftpPathNotFoundException)
        {
            return (true, false, string.Empty, "Remote file not found.", false, "Remote file not found.");
        }
        catch (OperationCanceledException)
        {
            entry.ResetSftp();
            throw;
        }
        catch (Exception ex)
        {
            if (IsSftpConnectionError(ex))
            {
                entry.ResetSftp();
            }
            return (true, true, string.Empty, string.Empty, false, ex.Message);
        }
        finally
        {
            ReleaseGateSafely(entry);
        }
    }

    private async Task<(HostEntry Entry, SftpClient Sftp)?> AcquireSftpAsync(SshHostConfig host, CancellationToken ct)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(host.Host))
        {
            return null;
        }

        var keyPath = ResolveIdentityFile(host);
        if (keyPath is null)
        {
            return null;
        }

        var entry = _entries.GetOrAdd(BuildHostKey(host, keyPath), _ => new HostEntry());
        if (!await TryWaitGateAsync(entry, ct))
        {
            return null;
        }

        try
        {
            if (IsDisposed)
            {
                entry.ResetSftp();
                ReleaseGateSafely(entry);
                return null;
            }

            if (entry.Sftp is null || !entry.Sftp.IsConnected)
            {
                entry.ResetSftp();

                // Bangun ConnectionInfo & PrivateKeyFile hanya saat membuat koneksi SFTP baru
                var conn = BuildConnectionInfo(host, keyPath);
                if (conn is null)
                {
                    ReleaseGateSafely(entry);
                    return null;
                }

                var sftp = new SftpClient(conn.Value.ConnectionInfo)
                {
                    OperationTimeout = TimeSpan.FromSeconds(30)
                };
                var effectivePort = host.Port is > 0 and <= 65535 ? host.Port : 22;
                sftp.HostKeyReceived += (_, e) =>
                {
                    e.CanTrust = VerifyKnownHostKey(host.Host.Trim(), effectivePort, e.HostKeyName, e.HostKey);
                };
                entry.Sftp = sftp;
                entry.SftpResources = conn.Value.Resources;
                await entry.Sftp.ConnectAsync(ct);
            }

            return (entry, entry.Sftp);
        }
        catch
        {
            entry.ResetSftp();
            ReleaseGateSafely(entry);
            return null;
        }
    }

    private static bool IsSftpConnectionError(Exception ex)
        => ex is SshConnectionException
            or SshOperationTimeoutException
            or SocketException
            or IOException;

    private static async Task<bool> TryWaitGateAsync(HostEntry entry, CancellationToken ct)
    {
        try
        {
            await entry.Gate.WaitAsync(ct);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private static void ReleaseGateSafely(HostEntry entry)
    {
        try
        {
            entry.Gate.Release();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private static byte[]? ReadStreamBounded(SftpClient sftp, string target, long maxBytes, CancellationToken ct)
    {
        using var stream = sftp.OpenRead(target);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes)
            {
                return null;
            }
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    // Validasi ketat path POSIX remote agar tidak bisa keluar dari DefaultRemotePath (blokir absolut, ~, dan traversal ..)
    public static bool TryResolveRemotePathWithinBase(
        string? basePath,
        string? rawPath,
        bool allowBaseRoot,
        out string resolvedPath,
        out string error)
    {
        resolvedPath = string.Empty;
        error = string.Empty;

        var normalizedBase = string.IsNullOrWhiteSpace(basePath)
            ? "."
            : basePath.Trim().Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrEmpty(normalizedBase))
        {
            normalizedBase = "/";
        }

        var trimmed = (rawPath ?? string.Empty).Trim().Replace('\\', '/');
        foreach (var ch in trimmed)
        {
            if (ch == '\0' || ch < 0x20)
            {
                error = "Remote path contains invalid control characters.";
                return false;
            }
        }

        if (string.IsNullOrEmpty(trimmed) || trimmed == ".")
        {
            if (!allowBaseRoot)
            {
                error = "Remote file path is required.";
                return false;
            }
            resolvedPath = normalizedBase;
            return true;
        }

        if (trimmed.StartsWith('/') || trimmed.StartsWith('~'))
        {
            error = $"Absolute or home-relative remote paths are not allowed outside '{normalizedBase}': {rawPath}";
            return false;
        }

        var segments = new List<string>();
        foreach (var seg in trimmed.Split('/'))
        {
            if (string.IsNullOrEmpty(seg) || seg == ".")
            {
                continue;
            }
            if (seg == "..")
            {
                if (segments.Count == 0)
                {
                    error = $"Remote path escapes base directory '{normalizedBase}': {rawPath}";
                    return false;
                }
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(seg);
        }

        if (segments.Count == 0)
        {
            if (!allowBaseRoot)
            {
                error = "Remote file path must point to a file inside the base directory.";
                return false;
            }
            resolvedPath = normalizedBase;
            return true;
        }

        var rel = string.Join('/', segments);
        resolvedPath = normalizedBase == "/" ? $"/{rel}" : $"{normalizedBase}/{rel}";
        return true;
    }

    // Verifikasi host key SSH terhadap ~/.ssh/known_hosts (mendukung plain host, [host]:port, dan hashed |1|... OpenSSH)
    internal static bool VerifyKnownHostKey(
        string host,
        int port,
        string? hostKeyName,
        byte[]? hostKey,
        string? knownHostsPath = null)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(hostKeyName) || hostKey is null || hostKey.Length == 0)
        {
            return false;
        }

        var filePath = string.IsNullOrWhiteSpace(knownHostsPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts")
            : knownHostsPath;

        if (!File.Exists(filePath))
        {
            return false;
        }

        var normalizedHost = host.Trim();
        var hostCandidates = port == 22
            ? new[] { normalizedHost, $"[{normalizedHost}]:22" }
            : new[] { $"[{normalizedHost}]:{port}" };

        var matched = false;
        try
        {
            foreach (var rawLine in File.ReadLines(filePath))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                {
                    continue;
                }

                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                var idx = 0;
                var isRevoked = false;
                if (parts.Length > 0 && parts[0].StartsWith('@'))
                {
                    if (string.Equals(parts[0], "@revoked", StringComparison.OrdinalIgnoreCase))
                    {
                        isRevoked = true;
                        idx = 1;
                    }
                    else
                    {
                        // Abaikan @cert-authority atau marker lain untuk verifikasi host key langsung
                        continue;
                    }
                }

                if (parts.Length < idx + 3)
                {
                    continue;
                }

                var hostField = parts[idx];
                var keyType = parts[idx + 1];
                var keyBase64 = parts[idx + 2];

                if (!MatchesKnownHostsEntry(hostField, hostCandidates))
                {
                    continue;
                }

                if (!string.Equals(keyType, hostKeyName, StringComparison.Ordinal))
                {
                    continue;
                }

                byte[] expectedBytes;
                try
                {
                    expectedBytes = Convert.FromBase64String(keyBase64);
                }
                catch (FormatException)
                {
                    continue;
                }

                if (expectedBytes.Length == hostKey.Length &&
                    CryptographicOperations.FixedTimeEquals(expectedBytes, hostKey))
                {
                    if (isRevoked)
                    {
                        return false;
                    }
                    matched = true;
                }
            }
        }
        catch
        {
            return false;
        }

        return matched;
    }

    private static bool MatchesKnownHostsEntry(string hostField, string[] hostCandidates)
    {
        foreach (var pattern in hostField.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = pattern.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('!'))
            {
                continue;
            }

            if (trimmed.StartsWith("|1|", StringComparison.Ordinal))
            {
                var hashParts = trimmed.Split('|');
                if (hashParts.Length != 4)
                {
                    continue;
                }

                try
                {
                    var salt = Convert.FromBase64String(hashParts[2]);
                    var expectedHash = Convert.FromBase64String(hashParts[3]);
                    foreach (var candidate in hostCandidates)
                    {
                        var actualHash = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(candidate));
                        if (actualHash.Length == expectedHash.Length &&
                            CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                        {
                            return true;
                        }
                    }
                }
                catch
                {
                }
                continue;
            }

            foreach (var candidate in hostCandidates)
            {
                if (string.Equals(trimmed, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static string? ResolveIdentityFile(SshHostConfig host)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(host.IdentityFile))
        {
            candidates.Add(ExpandUserPath(host.IdentityFile.Trim()));
        }
        else
        {
            var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
            candidates.Add(Path.Combine(sshDir, "id_ed25519"));
            candidates.Add(Path.Combine(sshDir, "id_rsa"));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static (ConnectionInfo ConnectionInfo, IDisposable[] Resources)? BuildConnectionInfo(SshHostConfig host, string keyPath)
    {
        PrivateKeyFile? key = null;
        PrivateKeyAuthenticationMethod? auth = null;
        try
        {
            key = new PrivateKeyFile(keyPath);
            var port = host.Port is > 0 and <= 65535 ? host.Port : 22;
            var user = string.IsNullOrWhiteSpace(host.Username) ? Environment.UserName : host.Username.Trim();
            auth = new PrivateKeyAuthenticationMethod(user, key);
            var connInfo = new ConnectionInfo(host.Host.Trim(), port, user, auth)
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            return (connInfo, [auth, key]);
        }
        catch
        {
            try { auth?.Dispose(); } catch { }
            try { key?.Dispose(); } catch { }
            return null;
        }
    }

    private static string ExpandUserPath(string raw)
    {
        if (raw.StartsWith("~/") || raw.StartsWith("~\\"))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, raw[2..]);
        }
        return raw;
    }

    private static string BuildHostKey(SshHostConfig host, string keyPath)
        => $"{host.Host.Trim()}|{host.Port}|{host.Username.Trim()}|{keyPath}";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var entry in _entries.Values)
        {
            // Hindari mem-dispose entry.Gate saat masih ada caller yang memegang lock
            var acquired = false;
            try
            {
                acquired = entry.Gate.Wait(0);
            }
            catch (ObjectDisposedException)
            {
            }

            entry.Dispose();

            if (acquired)
            {
                try { entry.Gate.Release(); } catch { }
                try { entry.Gate.Dispose(); } catch { }
            }
        }
        _entries.Clear();
    }
}
