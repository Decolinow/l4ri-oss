namespace Lari.AI.Observability.Logging.Sinks.Loki;

/// <summary>
/// Retries retryable failures (429, 5xx, timeouts, network errors) with
/// exponential backoff and jitter, honoring <c>Retry-After</c>. Other 4xx
/// answers are final. Delays use the injected clock, so they can be tested.
/// </summary>
internal sealed class LokiRetryingSender : ILokiBatchSender
{
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);

    private readonly ILokiBatchSender _inner;
    private readonly int _maxAttempts;
    private readonly TimeSpan _initialDelay;
    private readonly TimeSpan _maxDelay;
    private readonly TimeProvider _time;
    private readonly Action _onRetry;
    private readonly ILokiDiagnostics _diagnostics;
    private readonly Func<double> _jitter;

    internal LokiRetryingSender(
        ILokiBatchSender inner,
        LokiSinkOptions options,
        TimeProvider time,
        Action onRetry,
        ILokiDiagnostics diagnostics,
        Func<double>? jitter = null)
    {
        _inner = inner;
        _maxAttempts = options.RetryMaxAttempts;
        _initialDelay = options.RetryInitialDelay;
        _maxDelay = options.RetryMaxDelay;
        _time = time;
        _onRetry = onRetry;
        _diagnostics = diagnostics;
        _jitter = jitter ?? Random.Shared.NextDouble;
    }

    public async Task<PushResult> SendAsync(byte[] body, CancellationToken cancellationToken)
    {
        PushResult result = default;
        for (var attempt = 1; attempt <= _maxAttempts; attempt++)
        {
            result = await _inner.SendAsync(body, cancellationToken).ConfigureAwait(false);

            if (result.Outcome == PushOutcome.Success) return result;
            if (result.Outcome == PushOutcome.Rejected)
            {
                _diagnostics.Warn(
                    "rejected",
                    $"Loki rejected a push with status {result.StatusCode} and the batch was dropped. Check the URL, tenant header and credentials.");
                return result;
            }

            if (attempt == _maxAttempts) break;

            _onRetry();
            await Task.Delay(DelayFor(attempt, result.RetryAfter), _time, cancellationToken).ConfigureAwait(false);
        }

        _diagnostics.Warn(
            "unavailable",
            $"Loki was not reachable after {_maxAttempts} attempts (last status {(result.StatusCode?.ToString() ?? "none")}); the batch was dropped.");
        return result;
    }

    internal TimeSpan DelayFor(int attempt, TimeSpan? retryAfter)
    {
        var exponent = Math.Min(attempt - 1, 30);
        var backoff = TimeSpan.FromTicks((long)Math.Min(_initialDelay.Ticks * Math.Pow(2, exponent), _maxDelay.Ticks));

        // Equal jitter: half the backoff is fixed, the other half is random, so synchronized hosts spread out.
        var jittered = TimeSpan.FromTicks((long)(backoff.Ticks * (0.5 + (0.5 * Math.Clamp(_jitter(), 0, 1)))));

        if (retryAfter is { } requested)
        {
            var honored = requested > MaxRetryAfter ? MaxRetryAfter : requested;
            return honored > jittered ? honored : jittered;
        }

        return jittered;
    }
}
