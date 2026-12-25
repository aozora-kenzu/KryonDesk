using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace KryonDesk.Core.SystemServices;

// Menjaga agar hanya satu instance portable berjalan per lokasi folder executable
public sealed class SingleInstanceGuard : IDisposable
{
    private const int MaxMessageLineBytes = 1024;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(3);

    private readonly string _pipeName;
    private readonly Mutex _mutex;
    private readonly bool _isPrimary;
    private CancellationTokenSource? _pipeCts;
    private Task? _listenerTask;
    private int _released;
    private int _disposed;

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
        if (!_isPrimary || _pipeCts is not null || Volatile.Read(ref _released) != 0)
        {
            return;
        }

        _pipeCts = new CancellationTokenSource();
        var token = _pipeCts.Token;
        _listenerTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        _pipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(token).ConfigureAwait(false);

                    // Batasi ukuran baris (1 KB) dan waktu baca (3 detik) agar koneksi nakal tidak memicu DoS
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    readCts.CancelAfter(ReadTimeout);
                    var msg = await ReadBoundedLineAsync(server, MaxMessageLineBytes, readCts.Token).ConfigureAwait(false);
                    if (msg == "ACTIVATE")
                    {
                        ActivateRequested?.Invoke();
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }

                    try { await Task.Delay(150, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        });
    }

    public bool NotifyExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(timeout: 1200);
            using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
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
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        try { _pipeCts?.Cancel(); } catch { }
        WaitForListenerExit();

        if (_isPrimary)
        {
            try { _mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
            catch (ObjectDisposedException) { }
        }

        try { _mutex.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ReleaseForRestart();
        WaitForListenerExit();
        try { _pipeCts?.Dispose(); } catch { }
    }

    private void WaitForListenerExit()
    {
        var task = _listenerTask;
        if (task is null)
        {
            return;
        }

        try { task.Wait(TimeSpan.FromMilliseconds(500)); }
        catch { }
    }

    private static async Task<string?> ReadBoundedLineAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[Math.Min(256, maxBytes)];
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
}
