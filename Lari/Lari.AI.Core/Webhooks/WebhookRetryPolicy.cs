namespace Lari.AI.Core.Webhooks;

/// <summary>
/// When a failed delivery is tried again. The first attempt is immediate; after a failure the next one waits <see cref="Delays"/>[n],
/// each stretched by up to 20 percent of jitter so the retries of many deliveries do not arrive together. A receiver answer of 4xx other
/// than 408 and 429 is a refusal and is not retried; so is an address the network policy blocks. Everything else (5xx, 408, 429, a
/// timeout, a connection error) is retried until <see cref="MaxAttempts"/> attempts were made.
/// </summary>
public sealed class WebhookRetryPolicy
{
    /// <summary>The default policy: 7 attempts, waiting 10 s, 1 min, 5 min, 30 min, 2 h and 6 h between them.</summary>
    public static readonly WebhookRetryPolicy Default = new(
        [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(6)]);

    /// <summary>Creates a policy; there is one more attempt than there are delays.</summary>
    public WebhookRetryPolicy(IReadOnlyList<TimeSpan> delays)
    {
        ArgumentNullException.ThrowIfNull(delays);
        Delays = delays;
    }

    /// <summary>The wait before retry 1, 2, and so on.</summary>
    public IReadOnlyList<TimeSpan> Delays { get; }

    /// <summary>The most attempts one delivery gets.</summary>
    public int MaxAttempts => Delays.Count + 1;

    /// <summary>Whether an answer is worth another attempt.</summary>
    public static bool IsRetryable(int? statusCode)
        => statusCode is null or 408 or 429 or >= 500;

    /// <summary>
    /// The wait before the attempt that follows attempt number <paramref name="attemptsMade"/>, or <c>null</c> when the delivery is out of
    /// attempts. <paramref name="jitter"/> is a number from 0 to 1 (a random one in production).
    /// </summary>
    public TimeSpan? NextDelay(int attemptsMade, double jitter)
    {
        if (attemptsMade < 1 || attemptsMade > Delays.Count)
        {
            return null;
        }

        return Delays[attemptsMade - 1] * (1 + 0.2 * Math.Clamp(jitter, 0, 1));
    }
}
