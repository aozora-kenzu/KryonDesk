using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace KryonDesk.Core.SystemServices;

// Menjaga agar hanya satu instance portable berjalan per lokasi folder executable
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly string _pipeName;
    private readonly Mutex _mutex;
    private readonly bool _isPrimary;
    private CancellationTokenSource? _pipeCts;
    private bool _released;

    public bool IsPrimaryInstance => _isPrimary;
    public event Action? ActivateRequested;

    public SingleInstanceGuard(string appDirectory)
    {
        var normalized = appDirectory.Trim().ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
        var mutexName = $"Local\\KryonDesk_Instance_{hash}";
        _pipeName = $"KryonDesk_Pipe_{hash}";

        _mutex = new Mutex(initiallyOwned: true, mutexName, out var createdNew);
        _isPrimary = createdNew;
    }

    public void StartListening()
    {
        if (!_isPrimary || _pipeCts is not null)
        {
            return;
        }

        _pipeCts = new CancellationTokenSource();
        var token = _pipeCts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(token);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var msg = await reader.ReadLineAsync(token);
                    if (msg == "ACTIVATE")
                    {
                        ActivateRequested?.Invoke();
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(150, token).ConfigureAwait(false);
                }
            }
        }, token);
    }

    public bool NotifyExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
            client.Connect(timeout: 1200);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine("ACTIVATE");
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void ReleaseForRestart()
    {
        if (_released) return;
        _released = true;
        _pipeCts?.Cancel();
        if (_isPrimary)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
    }

    public void Dispose()
    {
        ReleaseForRestart();
        _pipeCts?.Dispose();
        _mutex.Dispose();
    }
}
