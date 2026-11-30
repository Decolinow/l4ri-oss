using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Lari.AI.Observability.Logging.Sinks.Loki;

/// <summary>Why an event did not reach Loki.</summary>
public static class LokiDropReason
{
    /// <summary>The queue was full.</summary>
    public const string QueueFull = "queue_full";
    /// <summary>Loki rejected the batch.</summary>
    public const string Rejected = "rejected";
    /// <summary>The push failed after the last retry.</summary>
    public const string RetriesExhausted = "retries_exhausted";
    /// <summary>The line was longer than the limit.</summary>
    public const string TooLarge = "too_large";
}

/// <summary>
/// Self-observability of the sink, meter <see cref="MeterName"/>:
/// <c>lari.logs.loki.sent</c>, <c>.dropped</c> (tag <c>reason</c>), <c>.retries</c>,
/// <c>.queue_depth</c> and <c>.batch_duration</c> (seconds).
/// </summary>
public sealed class LokiSinkMetrics : IDisposable
{
    /// <summary>Name of the meter.</summary>
    public const string MeterName = "Lari.AI.Observability.Loki";

    private readonly Meter _meter;
    private readonly bool _ownsMeter;
    private readonly Counter<long> _sent;
    private readonly Counter<long> _dropped;
    private readonly Counter<long> _retries;
    private readonly Histogram<double> _batchDuration;

    /// <summary>
    /// Creates the metrics; <paramref name="queueDepth"/> reports the events waiting in the queue. A meter is created when <paramref name="meter"/> is <c>null</c>.
    /// </summary>
    public LokiSinkMetrics(Func<long> queueDepth, Meter? meter = null)
    {
        ArgumentNullException.ThrowIfNull(queueDepth);
        _ownsMeter = meter is null;
        _meter = meter ?? new Meter(MeterName);
        _sent = _meter.CreateCounter<long>("lari.logs.loki.sent", "{event}", "Events accepted by Loki.");
        _dropped = _meter.CreateCounter<long>("lari.logs.loki.dropped", "{event}", "Events dropped before reaching Loki, by reason.");
        _retries = _meter.CreateCounter<long>("lari.logs.loki.retries", "{attempt}", "Push attempts repeated after a retryable failure.");
        _batchDuration = _meter.CreateHistogram<double>("lari.logs.loki.batch_duration", "s", "Time to push one batch, including retries.");
        _meter.CreateObservableGauge("lari.logs.loki.queue_depth", queueDepth, "{event}", "Events waiting in the sink queue.");
    }

    /// <summary>Counts events Loki accepted.</summary>
    public void Sent(long events) => _sent.Add(events);

    /// <summary>
    /// Counts events dropped before they reached Loki, by reason (see <see cref="LokiDropReason"/>).
    /// </summary>
    public void Dropped(long events, string reason) =>
        _dropped.Add(events, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Counts a push attempt repeated after a retryable failure.</summary>
    public void Retried() => _retries.Add(1);

    /// <summary>Records the time one batch took to push, including retries.</summary>
    public void BatchCompleted(TimeSpan duration) => _batchDuration.Record(duration.TotalSeconds);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsMeter) _meter.Dispose();
    }
}
