namespace Lari.AI.Observability.OpenTelemetry;

/// <summary>OTLP transport of the trace and metric exporters.</summary>
public enum LariOtlpProtocol
{
    /// <summary>OTLP over gRPC.</summary>
    Grpc = 0,
    /// <summary>OTLP over HTTP with protobuf.</summary>
    HttpProtobuf = 1,
}

/// <summary>
/// How metrics leave the host. Exactly one path is active so a series is never duplicated:
/// a Prometheus scrape of an endpoint the host maps (no OTLP metric exporter is created), or OTLP push.
/// </summary>
public enum LariMetricsMode
{
    /// <summary>Prometheus scrapes the host; no OTLP metric exporter is created.</summary>
    Scrape = 0,

    /// <summary>Metrics are pushed over OTLP to a collector.</summary>
    Otlp = 1,
}

/// <summary>Explicit options of the LARI OpenTelemetry pipeline.</summary>
public sealed class LariOpenTelemetryOptions
{
    /// <summary>Create OTLP exporters (traces always; metrics only in <see cref="LariMetricsMode.Otlp"/>).</summary>
    public bool ExportersEnabled { get; set; } = true;

    /// <summary>OTLP endpoint; when null the exporter default applies.</summary>
    public Uri? OtlpEndpoint { get; set; }

    /// <summary>Trace exporter endpoint; when null <see cref="OtlpEndpoint"/> applies.</summary>
    public Uri? TracesEndpoint { get; set; }

    /// <summary>Metric exporter endpoint (OTLP mode only); when null <see cref="OtlpEndpoint"/> applies.</summary>
    public Uri? MetricsEndpoint { get; set; }

    /// <summary>Overrides <see cref="ExportersEnabled"/> for the trace exporter when set.</summary>
    public bool? TracesExporterEnabled { get; set; }

    /// <summary>Overrides <see cref="ExportersEnabled"/> for the metric exporter when set (still requires <see cref="LariMetricsMode.Otlp"/>).</summary>
    public bool? MetricsExporterEnabled { get; set; }

    /// <summary>
    /// <c>service.name</c> of traces and metrics; when null or blank the host <c>ApplicationName</c> (assembly name) is used.
    /// </summary>
    public string? ServiceName { get; set; }

    /// <summary><c>grpc</c> or <c>http/protobuf</c>; when null the exporter default (or its environment variable) applies.</summary>
    public LariOtlpProtocol? Protocol { get; set; }

    /// <summary>Head sampling ratio for traces from 0 to 1; 1 (default) samples everything.</summary>
    public double SamplingRatio { get; set; } = 1.0;

    /// <summary>Single metrics path; the legacy configuration-driven overload keeps OTLP push for compatibility.</summary>
    public LariMetricsMode MetricsMode { get; set; } = LariMetricsMode.Otlp;

    /// <summary>Attach trace-based exemplars (trace id of the active span) to histogram measurements.</summary>
    public bool Exemplars { get; set; } = true;

    /// <summary>Extra resource attributes shared by traces and metrics (<c>service.version</c>, <c>deployment.environment</c>).</summary>
    public IDictionary<string, string> ResourceAttributes { get; set; } = new Dictionary<string, string>();

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> when the sampling ratio is not from 0 to 1 or an OTLP endpoint is not an http or https URL.
    /// </summary>
    public void Validate()
    {
        if (double.IsNaN(SamplingRatio) || SamplingRatio < 0 || SamplingRatio > 1)
            throw new InvalidOperationException("The trace sampling ratio must be between 0 and 1.");
        foreach (var endpoint in new[] { OtlpEndpoint, TracesEndpoint, MetricsEndpoint })
        {
            if (endpoint is not null && endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("The OTLP endpoint must be an http or https URL.");
        }
    }
}
