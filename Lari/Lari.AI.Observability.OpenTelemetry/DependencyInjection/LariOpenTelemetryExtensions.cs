using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using System.Diagnostics;

namespace Lari.AI.Observability.OpenTelemetry;

/// <summary>Registers OpenTelemetry tracing and metrics for a Lari host.</summary>
public static class LariOpenTelemetryExtensions
{
    /// <summary>Name of the activity source and the service.</summary>
    public const string ServiceName = "Lari.AI";

    /// <summary>
    /// Meter of the Anthropic provider (<c>lari.anthropic.thinking_blocks_dropped</c>). It is a name, not a reference:
    /// this package does not depend on a provider.
    /// </summary>
    public const string AnthropicMeterName = "Lari.AI.Providers.Anthropic";

    /// <summary>
    /// Meter of the Redis coordination project (<c>lari.login_attempts.fallback</c> and the <c>lari.redis.*</c> metrics). A name,
    /// not a reference, like <see cref="AnthropicMeterName"/>.
    /// </summary>
    public const string RedisMeterName = "Lari.AI.Distribution.Redis";

    /// <summary>
    /// Meter of the durable stores (<c>lari.store.duration</c> and <c>lari.store.errors</c>, recorded by the MongoDB command events and the
    /// Npgsql data source of the persistence packages). A name, not a reference, like <see cref="AnthropicMeterName"/>.
    /// </summary>
    public const string PersistenceMeterName = "Lari.AI.Persistence";

    /// <summary>
    /// Meter that Npgsql publishes itself (<c>db.client.connection.count</c>, <c>.max</c> and <c>.pending_requests</c> of the connection pool
    /// and the command instruments). Registering the name is harmless without PostgreSQL: a meter that nobody creates exports nothing.
    /// The pool panel of the Infrastructure dashboard reads these series.
    /// </summary>
    public const string NpgsqlMeterName = "Npgsql";

    /// <summary>Activity source that the MongoDB driver publishes itself (one span per operation and per command). A name, like <see cref="NpgsqlMeterName"/>.</summary>
    public const string MongoDbActivitySourceName = "MongoDB.Driver";

    /// <summary>Activity source of Lari traces.</summary>
    public static readonly ActivitySource ActivitySource = new(ServiceName);

    /// <summary>
    /// Registers the single, standardized OTel pipeline for the host:
    /// tracing + metrics, one shared <see cref="ResourceBuilder"/> so every
    /// signal reports the same service identity, and an OTLP exporter for
    /// both. <paramref name="additionalActivitySources"/>/
    /// <paramref name="additionalMeters"/> let callers register their own
    /// <see cref="ActivitySource"/>/<c>Meter</c> names (e.g. a runtime
    /// library's own diagnostics) without this project taking a dependency
    /// on them; the host, which already references both, passes the names
    /// in. Set <c>OpenTelemetry:Exporter:Otlp:Enabled</c> to <c>false</c> to
    /// keep instrumentation active without creating OTLP exporters. If the
    /// setting is absent, exporter registration remains enabled for backwards
    /// compatibility. Log/trace correlation is handled separately by
    /// <c>Lari.AI.Observability.Logging</c> (Serilog stays the single
    /// logging pipeline; it's enriched with the active trace/span id rather
    /// than replaced by a second OTel logging provider).
    /// </summary>
    public static IHostApplicationBuilder AddLariOpenTelemetry(
        this IHostApplicationBuilder builder,
        IEnumerable<string>? additionalActivitySources = null,
        IEnumerable<string>? additionalMeters = null)
    {
        var exporterEnabled = !string.Equals(
            builder.Configuration["OpenTelemetry:Exporter:Otlp:Enabled"],
            "false",
            StringComparison.OrdinalIgnoreCase);
        var configuredEndpoint = builder.Configuration["OpenTelemetry:Exporter:Otlp:Endpoint"];
        var options = new LariOpenTelemetryOptions
        {
            ExportersEnabled = exporterEnabled,
            OtlpEndpoint = !exporterEnabled || string.IsNullOrWhiteSpace(configuredEndpoint)
                ? null
                : new Uri(configuredEndpoint),
            MetricsMode = LariMetricsMode.Otlp,
            Exemplars = false,
        };

        return builder.AddLariOpenTelemetry(options, additionalActivitySources, additionalMeters);
    }

    /// <summary>
    /// Same pipeline as the configuration-driven overload, with every decision made by the caller:
    /// whether OTLP exporters exist, the protocol, the head sampling ratio, trace-based exemplars,
    /// extra resource attributes and the single metrics path (<see cref="LariMetricsMode"/>).
    /// </summary>
    public static IHostApplicationBuilder AddLariOpenTelemetry(
        this IHostApplicationBuilder builder,
        LariOpenTelemetryOptions options,
        IEnumerable<string>? additionalActivitySources = null,
        IEnumerable<string>? additionalMeters = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var plan = LariOpenTelemetryPlan.Create(options);
        var serviceName = string.IsNullOrWhiteSpace(options.ServiceName)
            ? builder.Environment.ApplicationName
            : options.ServiceName.Trim();
        var resourceBuilder = CreateResource(serviceName, options.ResourceAttributes);
        builder.Services.AddSingleton(plan);

        builder.Services.AddOpenTelemetry()
            .WithTracing(tracing =>
            {
                tracing.AddSource(ServiceName);
                // The gRPC client (Qdrant) creates its own span around the HTTP one once HTTP is traced; unless it is exported too, every
                // gRPC HTTP span points at a parent the trace store never receives.
                tracing.AddSource("Grpc.Net.Client");
                // Database spans of the requests and jobs that are already traced.
                tracing.AddSource(MongoDbActivitySourceName);
                tracing.AddProcessor(new RootlessDatabaseSpanFilter());
                foreach (var source in additionalActivitySources ?? [])
                {
                    tracing.AddSource(source);
                }

                tracing.SetResourceBuilder(resourceBuilder)
                       .SetSampler(plan.CreateSampler())
                       .AddAspNetCoreInstrumentation(options => options.Filter = IsTraceableRequest)
                       .AddHttpClientInstrumentation();

                if (plan.TracesExporter)
                {
                    tracing.AddOtlpExporter(exporter => plan.ApplyTo(exporter, OtlpSignal.Traces));
                }
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(ServiceName);
                metrics.AddMeter(AnthropicMeterName);
                metrics.AddMeter(RedisMeterName);
                metrics.AddMeter(PersistenceMeterName);
                metrics.AddMeter(NpgsqlMeterName);
                foreach (var meter in additionalMeters ?? [])
                {
                    metrics.AddMeter(meter);
                }

                metrics.SetResourceBuilder(resourceBuilder)
                       .AddAspNetCoreInstrumentation()
                       .AddHttpClientInstrumentation()
                       .AddRuntimeInstrumentation();

                if (plan.Exemplars)
                {
                    metrics.SetExemplarFilter(ExemplarFilterType.TraceBased);
                }

                if (plan.MetricsExporter)
                {
                    metrics.AddOtlpExporter(exporter => plan.ApplyTo(exporter, OtlpSignal.Metrics));
                }
            });

        return builder;
    }

    /// <summary>
    /// A database call that no request or job started (the polling of a background worker) is not exported: each one would be a trace of
    /// its own. The flag is cleared at the start, so the parent-based sampler drops the command spans below it too.
    /// </summary>
    internal sealed class RootlessDatabaseSpanFilter : BaseProcessor<Activity>
    {
        public override void OnStart(Activity data)
        {
            if (data.Source.Name == MongoDbActivitySourceName && data.Parent is null && data.ParentId is null)
            {
                data.IsAllDataRequested = false;
                data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
            }
        }
    }

    /// <summary>
    /// Health probes and the metrics scrape arrive every few seconds and would fill the trace store with one-span traces,
    /// so they are not traced (their metrics are kept). The scrape path is the documented default; a host that maps the
    /// endpoint elsewhere keeps tracing it.
    /// </summary>
    internal static bool IsTraceableRequest(Microsoft.AspNetCore.Http.HttpContext context) => IsTraceablePath(context.Request.Path.Value);

    internal static bool IsTraceablePath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return true;
        }

        return !(path.StartsWith("/health", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/metrics", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The resource shared by traces and metrics: service name plus the extra attributes.</summary>
    internal static ResourceBuilder CreateResource(string serviceName, IDictionary<string, string> attributes)
    {
        var resource = ResourceBuilder.CreateDefault().AddService(serviceName);
        var extra = attributes
            .Where(static a => !string.Equals(a.Key, "service.name", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(a.Value))
            .Select(static a => new KeyValuePair<string, object>(a.Key, a.Value))
            .ToList();
        return extra.Count == 0 ? resource : resource.AddAttributes(extra);
    }
}

internal enum OtlpSignal
{
    Traces,
    Metrics,
}

/// <summary>What the pipeline will register, decided once from the options so it can be asserted.</summary>
internal sealed record LariOpenTelemetryPlan(
    bool TracesExporter,
    bool MetricsExporter,
    LariOtlpProtocol? Protocol,
    Uri? Endpoint,
    double SamplingRatio,
    bool Exemplars,
    Uri? TracesEndpoint = null,
    Uri? MetricsEndpoint = null)
{
    internal static LariOpenTelemetryPlan Create(LariOpenTelemetryOptions options) => new(
        TracesExporter: options.TracesExporterEnabled ?? options.ExportersEnabled,
        MetricsExporter: (options.MetricsExporterEnabled ?? options.ExportersEnabled) && options.MetricsMode == LariMetricsMode.Otlp,
        Protocol: options.Protocol,
        Endpoint: options.OtlpEndpoint,
        SamplingRatio: options.SamplingRatio,
        Exemplars: options.Exemplars,
        TracesEndpoint: options.TracesEndpoint,
        MetricsEndpoint: options.MetricsEndpoint);

    internal Sampler CreateSampler() => CreateSampler(SamplingRatio);

    internal static Sampler CreateSampler(double ratio) => ratio switch
    {
        >= 1.0 => new ParentBasedSampler(new AlwaysOnSampler()),
        <= 0.0 => new ParentBasedSampler(new AlwaysOffSampler()),
        _ => new ParentBasedSampler(new TraceIdRatioBasedSampler(ratio)),
    };

    internal void ApplyTo(OtlpExporterOptions exporter, OtlpSignal signal)
    {
        if (Protocol is { } protocol)
            exporter.Protocol = protocol == LariOtlpProtocol.Grpc ? OtlpExportProtocol.Grpc : OtlpExportProtocol.HttpProtobuf;
        if (EndpointFor(signal) is not null) exporter.Endpoint = ResolveEndpoint(signal);
    }

    /// <summary>The endpoint of one signal: its own override, otherwise the shared endpoint.</summary>
    internal Uri? EndpointFor(OtlpSignal signal) =>
        (signal == OtlpSignal.Traces ? TracesEndpoint : MetricsEndpoint) ?? Endpoint;

    /// <summary>gRPC uses the endpoint as given; HTTP/protobuf needs the per-signal path when none is set.</summary>
    internal Uri ResolveEndpoint(OtlpSignal signal)
    {
        var endpoint = EndpointFor(signal)!;
        if (Protocol != LariOtlpProtocol.HttpProtobuf) return endpoint;

        var path = endpoint.AbsolutePath;
        if (path is not ("" or "/")) return endpoint;

        var suffix = signal == OtlpSignal.Traces ? "v1/traces" : "v1/metrics";
        return new Uri(endpoint.GetLeftPart(UriPartial.Authority) + "/" + suffix);
    }
}
