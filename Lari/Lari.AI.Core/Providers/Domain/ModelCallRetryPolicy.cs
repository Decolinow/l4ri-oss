using System.Net;
using System.Net.Http.Headers;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Core.Providers.Domain;

/// <summary>
/// The wait between repeats of a model call (<c>RuntimeLimits.ModelCallRetries</c>): the base delay, doubled for each earlier repeat, at most
/// 30 seconds, plus a small random share so callers that failed together do not come back together. A provider that says when to come back
/// (<see cref="LariException.RetryAfter"/>) is obeyed up to <see cref="MaximumRetryAfter"/>; a longer wait is not worth holding a run for, so
/// the call is not repeated on the same model. The one policy of the runtime's repeat of a model call and of the chat clients that repeat a request before any
/// of the answer was read.
/// </summary>
public static class ModelCallRetryPolicy
{
    private static readonly TimeSpan MaximumDelay = TimeSpan.FromSeconds(30);

    /// <summary>The longest wait a provider may ask for (<c>retry-after</c>) and still be called again on the same model.</summary>
    public static readonly TimeSpan MaximumRetryAfter = TimeSpan.FromSeconds(60);

    /// <summary>The largest share added to a wait as jitter (a quarter of it).</summary>
    public const double MaximumJitterShare = 0.25;

    /// <summary>The wait before repeat number <paramref name="repeat"/> (1 for the first); zero when the base delay is zero.</summary>
    public static TimeSpan DelayBefore(int repeat, TimeSpan baseDelay)
        => DelayBefore(repeat, baseDelay, retryAfter: null, jitter: 0);

    /// <summary>
    /// The wait before repeat number <paramref name="repeat"/> (1 for the first): the doubling backoff (zero when the base delay is zero) or the
    /// <paramref name="retryAfter"/> the provider asked for, whichever is longer, then <paramref name="jitter"/> (0 to 1, a share of
    /// <see cref="MaximumJitterShare"/>) added on top.
    /// </summary>
    public static TimeSpan DelayBefore(int repeat, TimeSpan baseDelay, TimeSpan? retryAfter, double jitter)
    {
        if (repeat < 1)
        {
            return TimeSpan.Zero;
        }

        var backoff = TimeSpan.Zero;
        if (baseDelay > TimeSpan.Zero)
        {
            var ticks = baseDelay.Ticks * Math.Pow(2, Math.Min(repeat - 1, 20));
            backoff = ticks >= MaximumDelay.Ticks ? MaximumDelay : TimeSpan.FromTicks((long)ticks);
        }

        var asked = retryAfter is { } value && value > TimeSpan.Zero ? value : TimeSpan.Zero;
        var delay = asked > backoff ? asked : backoff;
        if (delay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var share = Math.Clamp(jitter, 0d, 1d) * MaximumJitterShare;
        return delay + TimeSpan.FromTicks((long)(delay.Ticks * share));
    }

    /// <summary>Whether an HTTP status says the server could not serve the call now (408, 429, 502, 503, 504): the same request may succeed a moment later.</summary>
    public static bool IsTransientStatus(HttpStatusCode status)
        => status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    /// <summary>The wait a <c>Retry-After</c> header asks for (delta seconds or a date); <c>null</c> when absent, past or unreadable.</summary>
    public static TimeSpan? ReadRetryAfter(RetryConditionHeaderValue? header, DateTimeOffset? now = null)
    {
        var asked = header?.Delta ?? (header?.Date is { } at ? at - (now ?? DateTimeOffset.UtcNow) : null);
        return asked is { } value && value >= TimeSpan.Zero ? value : null;
    }

    /// <summary>The <c>retry-after</c> a provider attached to <paramref name="exception"/> (or to an exception it wraps); <c>null</c> when none.</summary>
    public static TimeSpan? RetryAfterOf(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is LariException { RetryAfter: { } retryAfter })
            {
                return retryAfter;
            }
        }

        return null;
    }

    /// <summary>False when the provider asked for a wait longer than <see cref="MaximumRetryAfter"/>: the same model is not called again for it.</summary>
    public static bool IsWorthWaitingFor(Exception exception)
        => RetryAfterOf(exception) is not { } retryAfter || retryAfter <= MaximumRetryAfter;
}
