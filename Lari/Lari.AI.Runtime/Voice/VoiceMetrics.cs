using System.Diagnostics.Metrics;

namespace Lari.AI.Runtime.Voice;

/// <summary>How long the stages of a spoken conversation take, for the metrics exporter.</summary>
public static class VoiceMetrics
{
    /// <summary>Name of the histogram, in milliseconds, tagged by <c>stage</c> and <c>engine</c>.</summary>
    public const string StageDurationName = "lari.voice.stage.duration";

    private static readonly Meter Meter = new(LariDiagnostics.ServiceName);
    private static readonly Histogram<double> StageDuration = Meter.CreateHistogram<double>(StageDurationName, "ms");

    /// <summary>Records one stage.</summary>
    public static void Record(string stage, string engine, double milliseconds)
        => StageDuration.Record(
            milliseconds, new KeyValuePair<string, object?>("stage", stage), new KeyValuePair<string, object?>("engine", engine));
}
