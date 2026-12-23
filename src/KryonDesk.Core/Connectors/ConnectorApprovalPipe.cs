using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace KryonDesk.Core.Connectors;

// Server Named Pipe lokal di proses host KryonDesk agar subproses `--mcp-bridge` (yang dipanggil agy / Copilot CLI)
// tetap dapat memunculkan kartu approval UI saat aksi Connector berstatus Ask, meskipun Composer sedang di mode Turbo
public sealed class ConnectorApprovalPipeServer : IAsyncDisposable
{
    public string PipeName { get; }
    private readonly Func<ConnectorApprovalRequest, CancellationToken, Task<bool>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;

    public ConnectorApprovalPipeServer(
        Func<ConnectorApprovalRequest, CancellationToken, Task<bool>> handler,
        string? pipeName = null)
    {
        PipeName = string.IsNullOrWhiteSpace(pipeName)
            ? $"kryondesk-conn-approval-{Environment.ProcessId}-{Guid.NewGuid():N}"
            : pipeName;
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
                    PipeOptions.Asynchronous);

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
            try
            {
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    return;
                }

                var req = JsonSerializer.Deserialize<ConnectorApprovalRequest>(line);
                var approved = false;
                if (req is not null)
                {
                    approved = await _handler(req, ct).ConfigureAwait(false);
                }

                await writer.WriteLineAsync(approved ? "{\"approved\":true}" : "{\"approved\":false}").ConfigureAwait(false);
            }
            catch
            {
                // Fail-closed: bila pipe terputus atau error, client menerima false
            }
        }
    }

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
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return false;
        }

        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(5000, cancellationToken).ConfigureAwait(false);

            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

            var payload = JsonSerializer.Serialize(request);
            await writer.WriteLineAsync(payload).ConfigureAwait(false);

            var responseLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(responseLine))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(responseLine);
            return doc.RootElement.TryGetProperty("approved", out var prop) && prop.GetBoolean();
        }
        catch
        {
            // Fail-closed: bila host KryonDesk tidak merespons, aksi Ask ditolak
            return false;
        }
    }
}
