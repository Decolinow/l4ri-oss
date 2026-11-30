using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Serilog.Core;
using Serilog.Events;

namespace Lari.Samples.ObservabilityShowcase;

/// <summary>One finished span, copied out of the OpenTelemetry pipeline. Only operational metadata is kept.</summary>
/// <param name="TraceId">The trace the span belongs to.</param>
/// <param name="SpanId">The span id.</param>
/// <param name="ParentSpanId">The parent span id, or <c>null</c> for a root.</param>
/// <param name="Source">The activity source name.</param>
/// <param name="Name">The span name.</param>
/// <param name="Label">A stable, content-free label built from the tags the sample chooses to show.</param>
/// <param name="IsError">True when the span status is Error.</param>
/// <param name="StartTicks">The start time in UTC ticks, used only to order siblings.</param>
public sealed record SpanRecord(string TraceId, string SpanId, string? ParentSpanId, string Source, string Name, string Label, bool IsError, long StartTicks);

/// <summary>One metric of the OpenTelemetry pipeline at the end of the workload.</summary>
/// <param name="Name">The instrument name.</param>
/// <param name="Unit">The unit, or an empty string.</param>
/// <param name="Kind">Counter, histogram, gauge and so on.</param>
/// <param name="Total">The sum of every point for a counter, the count of recordings for a histogram.</param>
/// <param name="Points">One <c>tag=value,...</c> text per point with the point's value, sorted.</param>
public sealed record MetricRecord(string Name, string Unit, string Kind, double Total, IReadOnlyList<string> Points);

/// <summary>One log event after redaction, as the sinks of the host receive it.</summary>
/// <param name="Level">The level.</param>
/// <param name="SourceContext">The logger category.</param>
/// <param name="Message">The rendered, redacted message.</param>
/// <param name="TraceId">The trace id the event carries, or <c>null</c>.</param>
/// <param name="Properties">The redacted properties, rendered as text.</param>
/// <param name="Exception">The redacted exception text, or an empty string.</param>
public sealed record LogRecord(
    LogEventLevel Level,
    string SourceContext,
    string Message,
    string? TraceId,
    IReadOnlyDictionary<string, string> Properties,
    string Exception);

/// <summary>
/// The in-memory exporter of the sample for spans. It is registered in the same OpenTelemetry tracer provider the host
/// uses, so it sees exactly what an OTLP exporter would be given.
/// </summary>
public sealed class SpanRecorder : BaseExporter<Activity>
{
    private readonly object _gate = new();
    private readonly List<SpanRecord> _spans = [];

    /// <summary>The spans exported so far, in the order they ended.</summary>
    public IReadOnlyList<SpanRecord> Spans
    {
        get
        {
            lock (_gate)
            {
                return _spans.ToArray();
            }
        }
    }

    /// <inheritdoc />
    public override ExportResult Export(in Batch<Activity> batch)
    {
        foreach (var activity in batch)
        {
            // Only these tags, and only their names and fixed values: never a prompt, a tool argument or a model answer.
            var label = string.Join(
                ' ',
                new[] { "lari.agent.name", "lari.tool.name", "gen_ai.operation.name", "gen_ai.request.model" }
                    .Select(key => (key, value: activity.GetTagItem(key)?.ToString()))
                    .Where(pair => !string.IsNullOrEmpty(pair.value))
                    .Select(pair => $"{pair.key}={pair.value}"));
            var parent = activity.ParentSpanId == default ? null : activity.ParentSpanId.ToHexString();
            lock (_gate)
            {
                _spans.Add(new SpanRecord(
                    activity.TraceId.ToHexString(),
                    activity.SpanId.ToHexString(),
                    parent,
                    activity.Source.Name,
                    activity.DisplayName,
                    label,
                    activity.Status == ActivityStatusCode.Error,
                    activity.StartTimeUtc.Ticks));
            }
        }

        return ExportResult.Success;
    }
}

/// <summary>The in-memory exporter of the sample for metrics.</summary>
public sealed class MetricRecorder : BaseExporter<Metric>
{
    private readonly object _gate = new();
    private readonly Dictionary<string, MetricRecord> _metrics = new(StringComparer.Ordinal);

    /// <summary>The latest value of every metric exported so far, by name.</summary>
    public IReadOnlyDictionary<string, MetricRecord> Metrics
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<string, MetricRecord>(_metrics, StringComparer.Ordinal);
            }
        }
    }

    /// <inheritdoc />
    public override ExportResult Export(in Batch<Metric> batch)
    {
        foreach (var metric in batch)
        {
            double total = 0;
            var points = new List<string>();
            foreach (var point in metric.GetMetricPoints())
            {
                var value = metric.MetricType switch
                {
                    MetricType.LongSum or MetricType.LongSumNonMonotonic => point.GetSumLong(),
                    MetricType.DoubleSum or MetricType.DoubleSumNonMonotonic => point.GetSumDouble(),
                    MetricType.LongGauge => point.GetGaugeLastValueLong(),
                    MetricType.DoubleGauge => point.GetGaugeLastValueDouble(),
                    MetricType.Histogram => point.GetHistogramCount(),
                    _ => 0d,
                };
                total += value;
                var tags = new List<string>();
                foreach (var tag in point.Tags)
                {
                    tags.Add($"{tag.Key}={tag.Value}");
                }

                tags.Sort(StringComparer.Ordinal);
                points.Add($"{string.Join(',', tags)} {value}".Trim());
            }

            points.Sort(StringComparer.Ordinal);
            lock (_gate)
            {
                _metrics[metric.Name] = new MetricRecord(metric.Name, metric.Unit ?? string.Empty, metric.MetricType.ToString(), total, points);
            }
        }

        return ExportResult.Success;
    }
}

/// <summary>
/// A Serilog sink registered through the <c>configureSinks</c> callback of <c>ConfigureLariObservability</c>. Because the
/// LARI redaction stage runs before every sink of that callback, what it records is what the console and the remote log
/// sinks would be given.
/// </summary>
public sealed class LogRecorder : ILogEventSink
{
    private readonly object _gate = new();
    private readonly List<LogRecord> _events = [];

    /// <summary>The redacted events received so far.</summary>
    public IReadOnlyList<LogRecord> Events
    {
        get
        {
            lock (_gate)
            {
                return _events.ToArray();
            }
        }
    }

    /// <inheritdoc />
    public void Emit(LogEvent logEvent)
    {
        var source = logEvent.Properties.TryGetValue("SourceContext", out var context)
            ? context.ToString().Trim('"')
            : string.Empty;
        var properties = logEvent.Properties
            .Where(pair => pair.Key != "SourceContext")
            .ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.Ordinal);
        var record = new LogRecord(
            logEvent.Level,
            source,
            logEvent.RenderMessage(),
            logEvent.TraceId?.ToHexString(),
            properties,
            logEvent.Exception?.ToString() ?? string.Empty);
        lock (_gate)
        {
            _events.Add(record);
        }
    }
}
