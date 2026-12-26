using System.Net;
using KryonDesk.Core.Storage;
using Polly;
using Polly.Retry;

namespace KryonDesk.Core.Providers;

// DelegatingHandler berbasis Polly v8 dengan auto-retry yang aman terhadap idempotency HTTP method
public sealed class ResilientHttpHandler : DelegatingHandler
{
    // Opsi per-request untuk mengaktifkan/menonaktifkan retry (default: aktif hanya untuk method read-only idempoten seperti GET/HEAD/OPTIONS)
    public static readonly HttpRequestOptionsKey<bool> AllowRetryKey = new("KryonDesk.AllowRetry");

    // Opsi per-request untuk mengizinkan retry saat kegagalan transport (HttpRequestException) & 500/502/504 pada method non-idempoten
    public static readonly HttpRequestOptionsKey<bool> AllowTransportRetryKey = new("KryonDesk.AllowTransportRetry");

    private readonly ResiliencePipeline<HttpResponseMessage> _fullRetryPipeline;
    private readonly ResiliencePipeline<HttpResponseMessage> _safeStatusRetryPipeline;
    private readonly AppLogService? _log;
    private readonly TimeSpan _maxRetryAfter = TimeSpan.FromSeconds(15);

    public ResilientHttpHandler(
        HttpMessageHandler innerHandler,
        AppLogService? log = null,
        int maxRetryAttempts = 3,
        TimeSpan? baseDelay = null)
        : base(innerHandler)
    {
        _log = log;
        var initialDelay = baseDelay ?? TimeSpan.FromSeconds(1);
        var attempts = Math.Max(0, maxRetryAttempts);

        _fullRetryPipeline = BuildPipeline(
            attempts,
            initialDelay,
            allowTransportRetry: true);

        _safeStatusRetryPipeline = BuildPipeline(
            attempts,
            initialDelay,
            allowTransportRetry: false);
    }

    // Method HTTP yang aman/idempoten untuk di-retry otomatis secara default
    public static bool IsSafeIdempotentMethod(HttpMethod method) =>
        method.Method.ToUpperInvariant() is "GET" or "HEAD" or "OPTIONS";

    public static bool IsTransientStatusCode(HttpStatusCode code) => code is
        HttpStatusCode.RequestTimeout or          // 408
        HttpStatusCode.TooManyRequests or         // 429
        HttpStatusCode.InternalServerError or     // 500
        HttpStatusCode.BadGateway or              // 502
        HttpStatusCode.ServiceUnavailable or      // 503
        HttpStatusCode.GatewayTimeout;            // 504

    // Status penolakan eksplisit sebelum eksekusi/billing (rate limit / overload / request timeout) yang aman di-retry pada POST opt-in
    public static bool IsSafePreExecutionRetryStatusCode(HttpStatusCode code) => code is
        HttpStatusCode.RequestTimeout or          // 408
        HttpStatusCode.TooManyRequests or         // 429
        HttpStatusCode.ServiceUnavailable;        // 503

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var isSafeMethod = IsSafeIdempotentMethod(request.Method);
        var allowRetry = request.Options.TryGetValue(AllowRetryKey, out var explicitAllowRetry)
            ? explicitAllowRetry
            : isSafeMethod;

        // Default fail-safe: POST/PUT/PATCH/DELETE tidak pernah di-retry otomatis tanpa opt-in eksplisit
        if (!allowRetry)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        // Pada method non-idempoten yang opt-in retry, kegagalan transport (HttpRequestException) tetap tidak di-retry kecuali diizinkan eksplisit
        var allowTransportRetry = request.Options.TryGetValue(AllowTransportRetryKey, out var explicitTransportRetry)
            ? explicitTransportRetry
            : isSafeMethod;

        byte[]? bufferedContent = null;
        if (request.Content is not null)
        {
            bufferedContent = await request.Content.ReadAsByteArrayAsync(cancellationToken);
        }

        var pipeline = allowTransportRetry ? _fullRetryPipeline : _safeStatusRetryPipeline;
        return await pipeline.ExecuteAsync(async ct =>
        {
            using var attemptReq = CloneRequest(request, bufferedContent);
            return await base.SendAsync(attemptReq, ct);
        }, cancellationToken);
    }

    private ResiliencePipeline<HttpResponseMessage> BuildPipeline(
        int maxRetryAttempts,
        TimeSpan initialDelay,
        bool allowTransportRetry)
    {
        return new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddRetry(new RetryStrategyOptions<HttpResponseMessage>
            {
                MaxRetryAttempts = maxRetryAttempts,
                BackoffType = DelayBackoffType.Exponential,
                Delay = initialDelay,
                UseJitter = true,
                ShouldHandle = args =>
                {
                    if (args.Outcome.Exception is HttpRequestException)
                    {
                        return ValueTask.FromResult(allowTransportRetry);
                    }

                    if (args.Outcome.Result is { } resp)
                    {
                        var shouldRetry = allowTransportRetry
                            ? IsTransientStatusCode(resp.StatusCode)
                            : IsSafePreExecutionRetryStatusCode(resp.StatusCode);
                        return ValueTask.FromResult(shouldRetry);
                    }

                    return ValueTask.FromResult(false);
                },
                DelayGenerator = args =>
                {
                    if (args.Outcome.Result?.Headers.RetryAfter is { } retryAfter)
                    {
                        TimeSpan? requested = null;
                        if (retryAfter.Delta is { } delta)
                        {
                            requested = delta;
                        }
                        else if (retryAfter.Date is { } date)
                        {
                            requested = date - DateTimeOffset.UtcNow;
                        }

                        if (requested is { } delay)
                        {
                            var clamped = delay < TimeSpan.Zero
                                ? TimeSpan.Zero
                                : (delay > _maxRetryAfter ? _maxRetryAfter : delay);
                            return ValueTask.FromResult<TimeSpan?>(clamped);
                        }
                    }

                    return ValueTask.FromResult<TimeSpan?>(null);
                },
                OnRetry = args =>
                {
                    var statusText = args.Outcome.Result is { } r
                        ? $"HTTP {(int)r.StatusCode}"
                        : args.Outcome.Exception?.GetType().Name ?? "TransientError";
                    _log?.Warn("HTTP", $"Retrying transient request ({statusText}), attempt #{args.AttemptNumber + 1} in {args.RetryDelay.TotalMilliseconds:0}ms.");
                    args.Outcome.Result?.Dispose();
                    return default;
                }
            })
            .Build();
    }

    private static HttpRequestMessage CloneRequest(HttpRequestMessage original, byte[]? bufferedContent)
    {
        var clone = new HttpRequestMessage(original.Method, original.RequestUri)
        {
            Version = original.Version,
            VersionPolicy = original.VersionPolicy
        };

        foreach (var header in original.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        // Salin seluruh HttpRequestOptions agar opsi kustom tetap terbawa di setiap retry
        foreach (var option in (IDictionary<string, object?>)original.Options)
        {
            ((IDictionary<string, object?>)clone.Options)[option.Key] = option.Value;
        }

        if (original.Content is not null && bufferedContent is not null)
        {
            var content = new ByteArrayContent(bufferedContent);
            foreach (var header in original.Content.Headers)
            {
                content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            clone.Content = content;
        }

        return clone;
    }
}
