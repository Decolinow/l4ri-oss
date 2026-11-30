using Lari.AI.Observability.Logging;
using Lari.AI.Observability.Logging.Context;
using Lari.AI.Observability.Logging.Sinks.Loki;
using Lari.AI.Observability.Logging.Sinks.Otlp;
using Lari.AI.Observability.OpenTelemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog;

namespace Lari.AI.Observability.Hosting;

/// <summary>
/// Adds the remote sink of the selected log path to the sink configuration.
/// Replaceable in tests.
/// </summary>
internal delegate void LogPathApplier(
    LoggerConfiguration sinks,
    LogPath path,
    IConfiguration configuration,
    LariObservabilityOptions options);

/// <summary>Registers the default observability of a Lari host.</summary>
public static class LariObservabilityExtensions
{
    /// <summary>
    /// One call that wires redacted console logging, at most one remote log
    /// path (OTLP logs when an OTLP endpoint is configured, otherwise the direct
    /// Loki sink when a Loki URL is configured, never both), request correlation
    /// (<c>correlation_id</c>, <c>tenant_id</c>, <c>service.version</c>,
    /// <c>deployment.environment</c>) and OpenTelemetry traces and metrics. With
    /// nothing configured the host logs to the console only.
    /// <see cref="LariLoggingExtensions.ConfigureLariLogging(WebApplicationBuilder, Action{LoggerConfiguration}?)"/>
    /// and <c>AddLariOpenTelemetry</c> keep working unchanged for hosts that do not use this method.
    /// <paramref name="logContextProvider"/> supplies the tenant; by default it is read from the
    /// <c>lari:tenant_id</c> claim of the request principal.
    /// </summary>
    public static WebApplicationBuilder ConfigureLariObservability(
        this WebApplicationBuilder builder,
        Action<LoggerConfiguration>? configureSinks = null,
        IEnumerable<string>? additionalActivitySources = null,
        IEnumerable<string>? additionalMeters = null,
        ILogContextProvider? logContextProvider = null)
    {
        return ConfigureLariObservability(
            builder,
            configureSinks,
            additionalActivitySources,
            additionalMeters,
            LogPathAppliers.Default,
            logContextProvider);
    }

    internal const string LogExportHandlerKey = "Lari.AI.Observability.LogExportHandler";

    /// <summary>
    /// Supplies the <see cref="HttpMessageHandler"/> that the OTLP (<c>http/protobuf</c> only) and Loki log sinks use,
    /// so a test host can capture log exports with a fake. Call it before <c>ConfigureLariObservability</c>;
    /// production hosts never need it. The sink takes ownership and disposes the handler.
    /// </summary>
    public static WebApplicationBuilder UseLariLogExportHandler(this WebApplicationBuilder builder, HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(handler);
        builder.Host.Properties[LogExportHandlerKey] = handler;
        return builder;
    }

    internal static WebApplicationBuilder ConfigureLariObservability(
        WebApplicationBuilder builder,
        Action<LoggerConfiguration>? configureSinks,
        IEnumerable<string>? additionalActivitySources,
        IEnumerable<string>? additionalMeters,
        LogPathApplier applier,
        ILogContextProvider? logContextProvider = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(applier);

        var options = LariObservabilityOptions.FromConfiguration(
            builder.Configuration,
            builder.Environment.EnvironmentName,
            builder.Environment.ApplicationName,
            ServiceVersion.OfEntryAssembly());
        if (builder.Host.Properties.TryGetValue(LogExportHandlerKey, out var handler))
            options.LogHttpMessageHandler = handler as HttpMessageHandler;
        var selection = LogPathSelection.Select(options);

        builder.Services.TryAddSingleton(options);
        builder.Services.TryAddSingleton(selection);
        builder.Services.AddHttpContextAccessor();
        if (options.Enabled) builder.Services.AddLariCorrelationId();

        // The host declares its scrape endpoint through this marker (MarkLariScrapeEndpointMapped); the
        // startup diagnostic reads it. Registered before the hosted service so either call order works.
        LariScrapeEndpointExtensions.GetOrAdd(builder.Services);
        builder.Services.AddHostedService<ScrapeEndpointDiagnostic>();

        builder.ConfigureLariLogging(
            sinks =>
            {
                if (selection.Path != LogPath.None)
                    applier(sinks, selection.Path, builder.Configuration, options);

                configureSinks?.Invoke(sinks);
            },
            enrichers => ConfigureEnrichers(enrichers, options, logContextProvider));

        if (selection.Warning is not null)
            Log.ForContext("SourceContext", "Lari.AI.Observability.Hosting").Warning("{Message}", selection.Warning);

        if (selection.Path == LogPath.Otlp)
        {
            // Header values are secrets: the line lists the names only.
            var headerNames = OtlpHeaderParser.Read(name => builder.Configuration[name]).Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
            if (headerNames.Length > 0)
                Log.ForContext("SourceContext", "Lari.AI.Observability.Hosting")
                    .Information("OTLP log export sends {HeaderCount} request headers: {HeaderNames}", headerNames.Length, headerNames);
        }

        if (options.Enabled)
        {
            builder.AddLariOpenTelemetry(
                new LariOpenTelemetryOptions
                {
                    // Each signal exports only when it has an endpoint (its own or the shared one).
                    ExportersEnabled = options.EffectiveTracesEndpoint is not null,
                    TracesExporterEnabled = options.EffectiveTracesEndpoint is not null,
                    MetricsExporterEnabled = options.EffectiveMetricsEndpoint is not null,
                    OtlpEndpoint = options.OtlpEndpoint,
                    TracesEndpoint = options.OtlpTracesEndpoint,
                    MetricsEndpoint = options.OtlpMetricsEndpoint,
                    Protocol = options.OtlpProtocol == LariObservabilityOptions.ProtocolHttpProtobuf
                        ? LariOtlpProtocol.HttpProtobuf
                        : LariOtlpProtocol.Grpc,
                    SamplingRatio = options.TracesSamplingRatio,
                    MetricsMode = options.MetricsMode,
                    Exemplars = options.MetricsExemplars,
                    ServiceName = options.ServiceName,
                    ResourceAttributes = options.ResourceAttributes(),
                },
                additionalActivitySources,
                WithRedactionMeter(additionalMeters));
        }

        return builder;
    }

    /// <summary>
    /// The caller's meters plus the logging self-metrics (redaction failures, Loki sink sent/dropped/retries/queue depth), without
    /// duplicates. The Loki meter is registered whether or not the sink is active: an idle meter exports nothing.
    /// </summary>
    internal static IReadOnlyList<string> WithRedactionMeter(IEnumerable<string>? additionalMeters) =>
        (additionalMeters ?? [])
            .Append(LariLoggingExtensions.RedactionMeterName)
            .Append(LokiSinkMetrics.MeterName)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static void ConfigureEnrichers(LoggerConfiguration enrichers, LariObservabilityOptions options, ILogContextProvider? provider)
    {
        if (!options.Enabled) return;

        // HttpContextAccessor keeps its state in one ambient store, so a new instance sees the request
        // that the host registered through AddHttpContextAccessor.
        enrichers.Enrich.With(new TenantIdEnricher(provider ?? new HttpContextLogContextProvider(new HttpContextAccessor())));
        if (!string.IsNullOrWhiteSpace(options.ServiceVersion))
            enrichers.Enrich.WithProperty("service.version", options.ServiceVersion);
        if (!string.IsNullOrWhiteSpace(options.Environment))
            enrichers.Enrich.WithProperty("deployment.environment", options.Environment);
    }
}

internal static class ServiceVersion
{
    internal static string? OfEntryAssembly()
    {
        var assembly = System.Reflection.Assembly.GetEntryAssembly();
        var version = assembly?.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion ?? assembly?.GetName().Version?.ToString();
        if (string.IsNullOrWhiteSpace(version)) return null;

        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus > 0 ? version[..plus] : version;
    }
}

internal static class LogPathAppliers
{
    /// <summary>Applier used by hosts: Path A adds the OTLP log sink, Path B the direct Loki sink.</summary>
    internal static LogPathApplier Default { get; } = static (sinks, path, configuration, options) =>
    {
        switch (path)
        {
            case LogPath.Loki:
                sinks.AddLokiSink(
                    configuration,
                    new LokiSinkDependencies { Handler = options.LogHttpMessageHandler },
                    options.ServiceName,
                    options.Environment);
                break;
            case LogPath.Otlp:
                sinks.AddOtlpLogSink(new OtlpLogSinkOptions
                {
                    Endpoint = options.EffectiveLogsEndpoint,
                    Protocol = options.OtlpProtocol,
                    ResourceAttributes = options.ResourceAttributes(),
                    ExcludedProperties = options.OtlpLogExcludedProperties,
                    PropertyNames = options.OtlpLogPropertyNames,
                    Headers = OtlpHeaderParser.Read(name => configuration[name]).ToDictionary(static p => p.Key, static p => p.Value),
                    HttpMessageHandler = options.LogHttpMessageHandler,
                });
                break;
        }
    };
}
