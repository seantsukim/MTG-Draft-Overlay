using System.Net;

namespace DraftOverlay.Core.Data;

/// <summary>Thrown for HTTP responses worth retrying (429, 408, 5xx). Carries the server's Retry-After if any.</summary>
public sealed class TransientHttpException(HttpStatusCode status, TimeSpan? retryAfter, string message)
    : HttpRequestException(message, null, status)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Exponential backoff with jitter for calls to 17Lands and Scryfall. Retries network errors, timeouts and
/// transient HTTP statuses; gives up immediately on permanent errors (404, 400...) or when the caller cancels.
/// </summary>
public sealed class RetryPolicy
{
    public int MaxAttempts { get; init; } = 5;
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>Injectable for tests so they do not actually sleep.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    /// <summary>Called before each retry with (attempt that failed, exception, delay).</summary>
    public Action<int, Exception, TimeSpan>? OnRetry { get; init; }

    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct = default)
    {
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await action(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < MaxAttempts && IsTransient(ex, ct))
            {
                var delay = ComputeDelay(attempt, ex);
                OnRetry?.Invoke(attempt, ex, delay);
                await Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    public static bool IsTransient(Exception ex, CancellationToken ct) => ex switch
    {
        TransientHttpException => true,
        HttpRequestException { StatusCode: null } => true,           // DNS, connection reset, TLS...
        HttpRequestException { StatusCode: { } s } => IsTransientStatus(s),
        TaskCanceledException when !ct.IsCancellationRequested => true, // HttpClient timeout
        IOException => true,
        _ => false,
    };

    public static bool IsTransientStatus(HttpStatusCode s) =>
        s is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)s >= 500;

    private TimeSpan ComputeDelay(int attempt, Exception ex)
    {
        if (ex is TransientHttpException { RetryAfter: { } ra } && ra > TimeSpan.Zero)
            return ra < MaxDelay ? ra : MaxDelay;
        double ms = BaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
        ms *= 0.8 + Random.Shared.NextDouble() * 0.4; // +-20% jitter
        return TimeSpan.FromMilliseconds(Math.Min(ms, MaxDelay.TotalMilliseconds));
    }

    /// <summary>Turns a non-success response into the right exception type for the retry policy.</summary>
    public static void EnsureSuccess(HttpResponseMessage response, string what)
    {
        if (response.IsSuccessStatusCode) return;
        var status = response.StatusCode;
        var msg = $"{what} failed: HTTP {(int)status} {response.ReasonPhrase}";
        if (IsTransientStatus(status))
        {
            TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
            throw new TransientHttpException(status, retryAfter, msg);
        }
        throw new HttpRequestException(msg, null, status);
    }
}
