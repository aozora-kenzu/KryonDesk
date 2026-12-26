using System.Net;

namespace KryonDesk.Core.SystemServices;

// Factory HttpClient bersama berbasis SocketsHttpHandler dengan rotasi koneksi DNS berkala
// dan Timeout.InfiniteTimeSpan agar batas waktu dikontrol secara eksplisit per panggilan lewat CancellationToken.
public static class SharedHttpClientFactory
{
    public static readonly TimeSpan DefaultPooledConnectionLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan DefaultPooledConnectionIdleTimeout = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);

    private static readonly Lazy<HttpClient> SharedInstance = new(
        () => CreateClient(DefaultPooledConnectionLifetime, DefaultPooledConnectionIdleTimeout, DefaultConnectTimeout),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static HttpClient Shared => SharedInstance.Value;

    public static HttpClient CreateClient(
        TimeSpan? pooledConnectionLifetime = null,
        TimeSpan? pooledConnectionIdleTimeout = null,
        TimeSpan? connectTimeout = null,
        HttpMessageHandler? innerHandler = null)
    {
        HttpMessageHandler handler = innerHandler ?? new SocketsHttpHandler
        {
            PooledConnectionLifetime = pooledConnectionLifetime ?? DefaultPooledConnectionLifetime,
            PooledConnectionIdleTimeout = pooledConnectionIdleTimeout ?? DefaultPooledConnectionIdleTimeout,
            ConnectTimeout = connectTimeout ?? DefaultConnectTimeout,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            MaxConnectionsPerServer = 8,
            AllowAutoRedirect = false
        };

        var client = new HttpClient(handler, disposeHandler: innerHandler is null)
        {
            // Kontrol timeout dilakukan per-request melalui CancellationTokenSource agar fleksibel dan bebas konflik
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KryonDesk/2.1");
        return client;
    }
}
