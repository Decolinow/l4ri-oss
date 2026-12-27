using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Lari.AI.Channels.Alexa;

/// <summary>
/// How long each stage of a voice request takes, in seconds, tagged <c>stage</c>: <c>verify</c>, <c>speaker</c>,
/// <c>shortcut</c>, <c>spend_gate</c>, <c>agent_run</c> and <c>total</c>. The percentiles of each come from the histogram.
/// </summary>
internal static class AlexaMetrics
{
    public const string Instrument = "lari_alexa_stage_duration_seconds";

    // The name the host already collects.
    private static readonly Meter Meter = new("Lari.AI.Runtime");

    private static readonly Histogram<double> Duration = Meter.CreateHistogram(
        Instrument, unit: "s", description: "Time of each stage of an Alexa voice request.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 1, 2, 3, 5, 8, 15, 30, 60] });

    public static Timing Time(string stage) => new(stage, Stopwatch.GetTimestamp());

    /// <summary>Records the time since it was made when disposed, however the stage ended.</summary>
    public readonly struct Timing(string stage, long started) : IDisposable
    {
        public void Dispose()
            => Duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("stage", stage));
    }
}
