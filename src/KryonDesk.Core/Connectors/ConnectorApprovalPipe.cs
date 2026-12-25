using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KryonDesk.Core.Connectors;

// Server Named Pipe lokal di proses host KryonDesk agar subproses `--mcp-bridge` (yang dipanggil agy / Copilot CLI)
// tetap dapat memunculkan kartu approval UI saat aksi Connector berstatus Ask, meskipun Composer sedang di mode Turbo
public sealed class ConnectorApprovalPipeServer : IAsyncDisposable
{
    public const string AuthTokenEnvVar = "KRYONDESK_APPROVAL_TOKEN";
    internal const int MaxRequestLineBytes = 64 * 1024;
    internal const int MaxResponseLineBytes = 4 * 1024;
    private static readonly TimeSpan ServerReadTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ClientResponseTimeout = TimeSpan.FromMinutes(5);

    public string PipeName { get; }
    public string AuthToken { get; }
    private readonly byte[] _authTokenBytes;
    private readonly Func<ConnectorApprovalRequest, CancellationToken, Task<bool>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;

    public ConnectorApprovalPipeServer(
        Func<ConnectorApprovalRequest, CancellationToken, Task<bool>> handler,
        string? pipeName = null,
        string? authToken = null)
    {
        PipeName = string.IsNullOrWhiteSpace(pipeName)
            ? $"kryondesk-conn-approval-{Environment.ProcessId}-{Guid.NewGuid():N}"
            : pipeName;
        AuthToken = string.IsNullOrWhiteSpace(authToken)
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()
            : authToken;
        _authTokenBytes = Encoding.UTF8.GetBytes(AuthToken);
        _handler = handler;
        _loopTask = Task.Run(() => ListenLoopAsync(_cts.Token));
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var connected = server;
                server = null;
                _ = Task.Run(() => HandleClientAsync(connected, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                try { await Task.Delay(50, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream stream, CancellationToken ct)
    {
        await using (stream)
        {
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            try
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(ServerReadTimeout);

                var line = await ReadBoundedLineAsync(stream, MaxRequestLineBytes, readCts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    await WriteDecisionSafeAsync(writer, approved: false).ConfigureAwait(false);
                    return;
                }

                // Wajib envelope JSON { "token": "...", "request": { ... } } dengan verifikasi waktu-konstan
                var root = JsonNode.Parse(line) as JsonObject;
                if (root is null ||
                    root["token"] is not JsonValue tokenVal ||
                    !tokenVal.TryGetValue<string>(out var providedToken) ||
                    string.IsNullOrEmpty(providedToken) ||
                    !CryptographicOperations.FixedTimeEquals(_authTokenBytes, Encoding.UTF8.GetBytes(providedToken)))
                {
                    await WriteDecisionSafeAsync(writer, approved: false).ConfigureAwait(false);
                    return;
                }

                var reqNode = root["request"];
                if (reqNode is not JsonObject)
                {
                    await WriteDecisionSafeAsync(writer, approved: false).ConfigureAwait(false);
                    return;
                }

                var req = reqNode.Deserialize<ConnectorApprovalRequest>();
                if (req is null)
                {
                    await WriteDecisionSafeAsync(writer, approved: false).ConfigureAwait(false);
                    return;
                }

                var approved = await _handler(req, ct).ConfigureAwait(false);
                await WriteDecisionSafeAsync(writer, approved).ConfigureAwait(false);
            }
            catch
            {
                // Fail-closed: bila pipe terputus, timeout, token salah, atau payload rusak, tolak aksi
                await WriteDecisionSafeAsync(writer, approved: false).ConfigureAwait(false);
            }
        }
    }

    private static async Task WriteDecisionSafeAsync(StreamWriter writer, bool approved)
    {
        try
        {
            await writer.WriteLineAsync(approved ? "{\"approved\":true}" : "{\"approved\":false}").ConfigureAwait(false);
        }
        catch
        {
            // Abaikan kegagalan tulis saat client sudah memutus koneksi
        }
    }

    internal static async Task<string?> ReadBoundedLineAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[Math.Min(4096, Math.Max(1, maxBytes))];
        using var ms = new MemoryStream();

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            var newlineIdx = Array.IndexOf(buffer, (byte)'\n', 0, read);
            var copyCount = newlineIdx >= 0 ? newlineIdx : read;
            if (ms.Length + copyCount > maxBytes)
            {
                // Tolak payload yang melebihi batas agar terhindar dari OOM DoS
                return null;
            }

            if (copyCount > 0)
            {
                ms.Write(buffer, 0, copyCount);
            }

            if (newlineIdx >= 0)
            {
                break;
            }
        }

        if (ms.Length == 0)
        {
            return null;
        }

        var raw = ms.ToArray();
        var len = raw.Length;
        if (len > 0 && raw[len - 1] == (byte)'\r')
        {
            len--;
        }

        return Encoding.UTF8.GetString(raw, 0, len);
    }

    internal static TimeSpan GetClientResponseTimeout() => ClientResponseTimeout;

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        try { await _loopTask.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}

public static class ConnectorApprovalPipeClient
{
    public static async Task<bool> RequestApprovalAsync(
        string pipeName,
        ConnectorApprovalRequest request,
        CancellationToken cancellationToken = default,
        string? authToken = null)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return false;
        }

        var resolvedToken = !string.IsNullOrWhiteSpace(authToken)
            ? authToken
            : Environment.GetEnvironmentVariable(ConnectorApprovalPipeServer.AuthTokenEnvVar);
        if (string.IsNullOrWhiteSpace(resolvedToken))
        {
            // Fail-closed: tanpa token autentikasi sesi, jangan mencoba menghubungi pipe
            return false;
        }

        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(5000, cancellationToken).ConfigureAwait(false);

            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            var payload = JsonSerializer.Serialize(new
            {
                token = resolvedToken,
                request
            });
            await writer.WriteLineAsync(payload.AsMemory(), cancellationToken).ConfigureAwait(false);

            // Beri batas waktu tunggu respons approval agar proses tidak menggantung selamanya bila host macet
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readCts.CancelAfter(ConnectorApprovalPipeServer.GetClientResponseTimeout());

            var responseLine = await ConnectorApprovalPipeServer
                .ReadBoundedLineAsync(client, ConnectorApprovalPipeServer.MaxResponseLineBytes, readCts.Token)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(responseLine))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(responseLine);
            return doc.RootElement.TryGetProperty("approved", out var prop) && prop.ValueKind == JsonValueKind.True;
        }
        catch
        {
            // Fail-closed: bila host KryonDesk tidak merespons, aksi Ask ditolak
            return false;
        }
    }
}
