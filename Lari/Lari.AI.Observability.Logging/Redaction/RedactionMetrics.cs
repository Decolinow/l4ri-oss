using System.Diagnostics.Metrics;

namespace Lari.AI.Observability.Logging.Redaction;

/// <summary>
/// Self-observability of the redaction stage, meter <see cref="MeterName"/>:
/// <c>lari.logs.redaction.failures</c> (tag <c>exception.type</c>). The tag is the exception type name;
/// nothing from the event (message, properties) or from the exception message is ever recorded.
/// </summary>
internal static class RedactionMetrics
{
    internal const string MeterName = LariLoggingExtensions.RedactionMeterName;

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Failures = Meter.CreateCounter<long>(
        "lari.logs.redaction.failures",
        "{event}",
        "Events dropped because redaction itself failed, by exception type.");

    internal static void Failed(Exception exception) =>
        Failures.Add(1, new KeyValuePair<string, object?>("exception.type", exception.GetType().Name));
}
