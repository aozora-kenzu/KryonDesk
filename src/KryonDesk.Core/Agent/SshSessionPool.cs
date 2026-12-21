using System.Collections.Concurrent;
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

// Pool koneksi SSH & SFTP persisten berbasis SSH.NET (mengurangi handshake berulang tiap tool call)
public sealed class SshSessionPool : ISshSessionClient
{
    private sealed class HostEntry : IDisposable
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public SshClient? Ssh { get; set; }
        public SftpClient? Sftp { get; set; }

        public void Dispose()
        {
            try { Ssh?.Dispose(); } catch { }
            try { Sftp?.Dispose(); } catch { }
            Gate.Dispose();
        }
    }

    private readonly ConcurrentDictionary<string, HostEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public async Task<(bool Handled, int ExitCode, string StdOut, string StdErr)> TryRunCommandAsync(
        SshHostConfig host,
        string command,
        CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(host.Host))
        {
            return (false, -1, string.Empty, string.Empty);
        }

        var keyPath = ResolveIdentityFile(host);
        if (keyPath is null)
        {
            return (false, -1, string.Empty, string.Empty);
        }

        var entry = _entries.GetOrAdd(BuildHostKey(host, keyPath), _ => new HostEntry());
        await entry.Gate.WaitAsync(ct);
        try
        {
            var connInfo = BuildConnectionInfo(host, keyPath);
            if (connInfo is null)
            {
                return (false, -1, string.Empty, string.Empty);
            }

            if (entry.Ssh is null || !entry.Ssh.IsConnected)
            {
                entry.Ssh?.Dispose();
                entry.Ssh = new SshClient(connInfo);
                await entry.Ssh.ConnectAsync(ct);
            }

            var quotedDir = WorkspaceTools.QuotePosixRemotePath(host.DefaultRemotePath);
            var fullCmd = $"cd {quotedDir} && {command}";

            using var sshCmd = entry.Ssh.CreateCommand(fullCmd);
            sshCmd.CommandTimeout = TimeSpan.FromSeconds(120);
            var result = await Task.Run(() => sshCmd.Execute(), ct);
            return (true, sshCmd.ExitStatus ?? 0, result ?? string.Empty, sshCmd.Error ?? string.Empty);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            try { entry.Ssh?.Dispose(); } catch { }
            entry.Ssh = null;
            return (false, -1, string.Empty, string.Empty);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<(bool Handled, bool Exists, string Content, string Error)> TryReadFileAsync(
        SshHostConfig host,
        string remotePath,
        CancellationToken ct = default)
    {
        var sftpPrep = await AcquireSftpAsync(host, ct);
        if (sftpPrep is null) return (false, false, string.Empty, string.Empty);

        var (entry, sftp) = sftpPrep.Value;
        try
        {
            var target = CombineRemotePath(host.DefaultRemotePath, remotePath);
            var exists = await Task.Run(() => sftp.Exists(target), ct);
            if (!exists)
            {
                return (true, false, string.Empty, string.Empty);
            }

            using var ms = new MemoryStream();
            await Task.Run(() => sftp.DownloadFile(target, ms), ct);
            return (true, true, Encoding.UTF8.GetString(ms.ToArray()), string.Empty);
        }
        catch (SftpPathNotFoundException)
        {
            return (true, false, string.Empty, string.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Jangan menganggap error izin/jaringan sebagai file belum ada
            return (true, true, string.Empty, ex.Message);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<(bool Handled, string Error)> TryWriteFileAsync(
        SshHostConfig host,
        string remotePath,
        string content,
        CancellationToken ct = default)
    {
        var sftpPrep = await AcquireSftpAsync(host, ct);
        if (sftpPrep is null) return (false, string.Empty);

        var (entry, sftp) = sftpPrep.Value;
        try
        {
            var target = CombineRemotePath(host.DefaultRemotePath, remotePath);
            var bytes = Encoding.UTF8.GetBytes(content);
            using var ms = new MemoryStream(bytes);
            await Task.Run(() => sftp.UploadFile(ms, target, canOverride: true), ct);
            return (true, string.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (true, ex.Message);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<(bool Handled, List<string> Items, string Error)> TryListDirectoryAsync(
        SshHostConfig host,
        string remotePath,
        CancellationToken ct = default)
    {
        var sftpPrep = await AcquireSftpAsync(host, ct);
        if (sftpPrep is null) return (false, [], string.Empty);

        var (entry, sftp) = sftpPrep.Value;
        try
        {
            var target = CombineRemotePath(host.DefaultRemotePath, remotePath);
            var items = await Task.Run(() =>
                sftp.ListDirectory(target)
                    .Where(e => e.Name is not ("." or ".."))
                    .OrderByDescending(e => e.IsDirectory)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(e => e.IsDirectory ? $"[DIR]  {e.Name}" : $"[FILE] {e.Name} ({e.Length} bytes)")
                    .ToList(), ct);
            return (true, items, string.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (true, [], ex.Message);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private async Task<(HostEntry Entry, SftpClient Sftp)?> AcquireSftpAsync(SshHostConfig host, CancellationToken ct)
    {
        if (_disposed || string.IsNullOrWhiteSpace(host.Host))
        {
            return null;
        }

        var keyPath = ResolveIdentityFile(host);
        if (keyPath is null)
        {
            return null;
        }

        var entry = _entries.GetOrAdd(BuildHostKey(host, keyPath), _ => new HostEntry());
        await entry.Gate.WaitAsync(ct);
        try
        {
            var connInfo = BuildConnectionInfo(host, keyPath);
            if (connInfo is null)
            {
                entry.Gate.Release();
                return null;
            }

            if (entry.Sftp is null || !entry.Sftp.IsConnected)
            {
                entry.Sftp?.Dispose();
                entry.Sftp = new SftpClient(connInfo);
                await entry.Sftp.ConnectAsync(ct);
            }

            return (entry, entry.Sftp);
        }
        catch
        {
            try { entry.Sftp?.Dispose(); } catch { }
            entry.Sftp = null;
            entry.Gate.Release();
            return null;
        }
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

    private static ConnectionInfo? BuildConnectionInfo(SshHostConfig host, string keyPath)
    {
        try
        {
            var key = new PrivateKeyFile(keyPath);
            var port = host.Port is > 0 and <= 65535 ? host.Port : 22;
            var user = string.IsNullOrWhiteSpace(host.Username) ? Environment.UserName : host.Username.Trim();
            return new ConnectionInfo(host.Host.Trim(), port, user, new PrivateKeyAuthenticationMethod(user, key))
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
        }
        catch
        {
            return null;
        }
    }

    private static string CombineRemotePath(string? basePath, string? rawPath)
    {
        var trimmed = (rawPath ?? string.Empty).Trim().Replace('\\', '/');
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.IsNullOrWhiteSpace(basePath) ? "." : basePath.Trim();
        }
        if (trimmed.StartsWith('/') || trimmed.StartsWith("~/"))
        {
            return trimmed;
        }
        var root = string.IsNullOrWhiteSpace(basePath) ? "." : basePath.Trim().TrimEnd('/');
        return $"{root}/{trimmed.TrimStart('/')}";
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
        _disposed = true;
        foreach (var entry in _entries.Values)
        {
            entry.Dispose();
        }
        _entries.Clear();
    }
}
