using System.Net;
using KryonDesk.Core.Storage;
using Polly;
using Polly.Retry;

namespace KryonDesk.Core.Providers;

// DelegatingHandler berbasis Polly v8 dengan auto-retry exponential backoff + jitter & dukungan header Retry-After
public sealed class ResilientHttpHandler : DelegatingHandler
{
    // Opsi per-request untuk menonaktifkan auto-retry (mis. pemanggilan MCP tools/call yang non-idempoten)
    public static readonly HttpRequestOptionsKey<bool> AllowRetryKey = new("KryonDesk.AllowRetry");

    private readonly ResiliencePipeline<HttpResponseMessage> _pipeline;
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

        _pipeline = new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddRetry(new RetryStrategyOptions<HttpResponseMessage>
            {
                MaxRetryAttempts = Math.Max(0, maxRetryAttempts),
                BackoffType = DelayBackoffType.Exponential,
                Delay = initialDelay,
                UseJitter = true,
                ShouldHandle = args =>
                {
                    if (args.Outcome.Exception is HttpRequestException)
                    {
                        return ValueTask.FromResult(true);
                    }

                    if (args.Outcome.Result is { } resp)
                    {
                        return ValueTask.FromResult(IsTransientStatusCode(resp.StatusCode));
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

    public static bool IsTransientStatusCode(HttpStatusCode code) => code is
        HttpStatusCode.RequestTimeout or          // 408
        HttpStatusCode.TooManyRequests or         // 429
        HttpStatusCode.InternalServerError or     // 500
        HttpStatusCode.BadGateway or              // 502
        HttpStatusCode.ServiceUnavailable or      // 503
        HttpStatusCode.GatewayTimeout;            // 504

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Patuhi opt-out retry eksplisit untuk operasi non-idempoten
        if (request.Options.TryGetValue(AllowRetryKey, out var allowRetry) && !allowRetry)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        byte[]? bufferedContent = null;
        if (request.Content is not null)
        {
            bufferedContent = await request.Content.ReadAsByteArrayAsync(cancellationToken);
        }

        return await _pipeline.ExecuteAsync(async ct =>
        {
            using var attemptReq = CloneRequest(request, bufferedContent);
            return await base.SendAsync(attemptReq, ct);
        }, cancellationToken);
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
