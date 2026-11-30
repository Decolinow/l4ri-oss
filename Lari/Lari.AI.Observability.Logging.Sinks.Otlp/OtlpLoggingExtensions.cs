using Serilog;
using Serilog.Sinks.OpenTelemetry;

namespace Lari.AI.Observability.Logging.Sinks.Otlp;

/// <summary>Adds the OTLP log sink to a Serilog configuration.</summary>
public static class OtlpLoggingExtensions
{
    /// <summary>
    /// Exports log events over OTLP with the given resource attributes. The export queue is bounded and
    /// drops events beyond <see cref="OtlpLogSinkOptions.QueueLimit"/>; a failing collector never reaches
    /// the caller. <c>trace_id</c> and <c>span_id</c> are native OTLP log fields; every other event
    /// property, including <c>tenant_id</c> and <c>correlation_id</c>, becomes a log attribute and is
    /// omitted when the event has no value for it. Properties named by
    /// <see cref="OtlpLogSinkOptions.ExcludedProperties"/> (default <c>RequestId</c> and <c>ConnectionId</c>) and the
    /// Serilog <c>TraceId</c>/<c>SpanId</c> duplicates of the native fields are not exported.
    /// </summary>
    public static LoggerConfiguration AddOtlpLogSink(this LoggerConfiguration loggerConfiguration, OtlpLogSinkOptions options)
    {
        ArgumentNullException.ThrowIfNull(loggerConfiguration);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        // The OTLP sink runs in its own logger so that the filter sits between the (already redacted) event
        // and the sink; the wrapper owns and disposes that logger.
        var exporter = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.OpenTelemetry(sink => Apply(sink, options))
            .CreateLogger();
        return loggerConfiguration.WriteTo.Sink(
            new PropertyFilteringSink(exporter, options.ExcludedProperties ?? [], options.DropDuplicateTraceProperties, options.PropertyNames));
    }

    internal static void Apply(BatchedOpenTelemetrySinkOptions sink, OtlpLogSinkOptions options)
    {
        sink.Endpoint = options.ResolveEndpoint();
        sink.Protocol = options.Protocol == OtlpLogSinkOptions.ProtocolGrpc ? OtlpProtocol.Grpc : OtlpProtocol.HttpProtobuf;
        sink.ResourceAttributes = options.ResourceAttributes.ToDictionary(static p => p.Key, static p => (object)p.Value);
        if (options.Headers is { Count: > 0 })
        {
            sink.Headers = options.Headers.ToDictionary(static p => p.Key, static p => p.Value);
        }

        sink.IncludedData =
            IncludedData.TraceIdField
            | IncludedData.SpanIdField
            | IncludedData.MessageTemplateTextAttribute
            | IncludedData.SpecRequiredResourceAttributes;
        sink.BatchingOptions.BatchSizeLimit = options.BatchSizeLimit;
        sink.BatchingOptions.BufferingTimeLimit = options.BufferingTimeLimit;
        sink.BatchingOptions.QueueLimit = options.QueueLimit;

        if (options.HttpMessageHandler is not null && options.Protocol == OtlpLogSinkOptions.ProtocolHttpProtobuf)
            sink.HttpMessageHandler = options.HttpMessageHandler;
    }
}
