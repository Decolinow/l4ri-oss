using System.Diagnostics;
using System.Diagnostics.Metrics;
using Serilog.Events;

namespace Lari.AI.Observability.Logging.Sinks.Loki.Tests.Load;

internal sealed record LoadResult(
    string Scenario,
    long Produced,
    long Sent,
    long Dropped,
    double P50Microseconds,
    double P99Microseconds,
    double MaxMicroseconds,
    long PeakQueuedEvents,
    long PeakQueuedBytes,
    long RetainedBytes,
    TimeSpan Elapsed)
{
    public override string ToString() =>
        $"{Scenario}: produced={Produced} sent={Sent} dropped={Dropped} p50={P50Microseconds:F1}us p99={P99Microseconds:F1}us "
        + $"max={MaxMicroseconds:F1}us peakQueuedEvents={PeakQueuedEvents} peakQueuedBytes={PeakQueuedBytes} retainedBytes={RetainedBytes} "
        + $"elapsed={Elapsed.TotalSeconds:F1}s";
}

/// <summary>
/// Drives a real <see cref="LokiSink"/> (real clock, real batching and retry) at a fixed event rate against a fake
/// Loki handler and measures what the caller of <c>Emit</c> sees.
/// </summary>
internal static class LoadRunner
{
    public static async Task<LoadResult> RunAsync(
        string scenario,
        HttpMessageHandler loki,
        LokiSinkOptions options,
        int eventsPerSecond,
        TimeSpan duration)
    {
        var produced = checked((int)(eventsPerSecond * duration.TotalSeconds));

        // Events are built before the baseline so the measurement covers the sink, not the generator.
        var events = new LogEvent[produced];
        for (var i = 0; i < produced; i++) events[i] = TestEvents.WithApp("load-event " + i, i);

        using var meter = new Meter("lari-loki-load-" + Guid.NewGuid());
        using var capture = new MetricCapture(meter);
        var baseline = GC.GetTotalMemory(forceFullCollection: true);

        var sink = new LokiSink(options, new LokiSinkDependencies { Handler = loki, Meter = meter });
        var latencies = new long[produced];
        long peakEvents = 0, peakBytes = 0;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                peakEvents = Math.Max(peakEvents, sink.QueuedEvents);
                peakBytes = Math.Max(peakBytes, sink.QueuedBytes);
                try
                {
                    await Task.Delay(2, stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        });

        var watch = Stopwatch.StartNew();
        await Task.Factory.StartNew(
            () =>
            {
                var ticksPerEvent = Stopwatch.Frequency / (double)eventsPerSecond;
                var start = Stopwatch.GetTimestamp();
                for (var i = 0; i < produced; i++)
                {
                    var due = start + (long)(i * ticksPerEvent);
                    var spin = new SpinWait();
                    while (Stopwatch.GetTimestamp() < due) spin.SpinOnce(sleep1Threshold: -1);

                    var before = Stopwatch.GetTimestamp();
                    sink.Emit(events[i]);
                    latencies[i] = Stopwatch.GetTimestamp() - before;
                }
            },
            TaskCreationOptions.LongRunning).ConfigureAwait(false);
        watch.Stop();

        // Memory is read while the sink is alive and under pressure, after the generator's garbage is gone.
        var retained = Math.Max(0, GC.GetTotalMemory(forceFullCollection: true) - baseline);
        peakEvents = Math.Max(peakEvents, sink.QueuedEvents);
        peakBytes = Math.Max(peakBytes, sink.QueuedBytes);

        await stop.CancelAsync().ConfigureAwait(false);
        await sampler.ConfigureAwait(false);
        await Task.Run(sink.Dispose).ConfigureAwait(false);

        var sent = capture.Total("lari.logs.loki.sent");
        var dropped = capture.SumStartingWith("lari.logs.loki.dropped");

        Array.Sort(latencies);
        static double Micro(long ticks) => ticks * 1_000_000d / Stopwatch.Frequency;
        var result = new LoadResult(
            scenario,
            produced,
            sent,
            dropped,
            Micro(latencies[latencies.Length / 2]),
            Micro(latencies[(int)Math.Ceiling(latencies.Length * 0.99) - 1]),
            Micro(latencies[^1]),
            peakEvents,
            peakBytes,
            retained,
            watch.Elapsed);

        var report = Environment.GetEnvironmentVariable(LoadGate.ReportVariable);
        if (!string.IsNullOrWhiteSpace(report)) await File.AppendAllTextAsync(report, result + Environment.NewLine).ConfigureAwait(false);
        return result;
    }
}
