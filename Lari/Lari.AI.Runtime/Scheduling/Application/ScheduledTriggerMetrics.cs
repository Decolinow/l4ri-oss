using System.Diagnostics;
using System.Diagnostics.Metrics;
using Lari.AI.Core.Scheduling.Ports;

namespace Lari.AI.Runtime.Scheduling.Application;

/// <summary>Counts and times scheduled trigger runs, per trigger and outcome.</summary>
internal static class ScheduledTriggerMetrics
{
    private static readonly Meter Meter = new(LariDiagnostics.ServiceName);

    private static readonly Counter<long> Runs = Meter.CreateCounter<long>(
        "lari.scheduler.trigger.runs",
        description: "Scheduled trigger runs, by trigger and outcome.");

    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(
        "lari.scheduler.trigger.duration",
        unit: "s",
        description: "How long a scheduled trigger run took, by trigger.");

    public static void Record(string trigger, ScheduledTriggerOutcome outcome, TimeSpan duration)
    {
        var triggerTag = new KeyValuePair<string, object?>("trigger", trigger);
        Runs.Add(1, triggerTag, new KeyValuePair<string, object?>("outcome", outcome.ToString().ToLowerInvariant()));
        Duration.Record(duration.TotalSeconds, triggerTag);
    }
}
