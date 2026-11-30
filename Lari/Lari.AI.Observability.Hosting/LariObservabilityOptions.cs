using Lari.AI.Observability.Logging.Naming;
using Lari.AI.Observability.Logging.Sinks.Otlp;
using Lari.AI.Observability.OpenTelemetry;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Observability.Hosting;

/// <summary>
/// Options of the default observability registration, read from
/// <c>Lari:Observability:*</c> plus the two keys that select a log path
/// (<c>Logging:Loki:Enabled</c> and <c>Logging:Loki:Url</c>). Validation fails
/// fast with a message that names the key and never prints its value.
/// </summary>
public sealed class LariObservabilityOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Lari:Observability";
    /// <summary>Value of the OTLP protocol setting for gRPC.</summary>
    public const string ProtocolGrpc = "grpc";
    /// <summary>Value of the OTLP protocol setting for HTTP with protobuf.</summary>
    public const string ProtocolHttpProtobuf = "http/protobuf";

    /// <summary>Master switch of the default registration (default true).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Value of <c>deployment.environment</c>; defaults to the host environment name.</summary>
    public string? Environment { get; set; }

    /// <summary>
    /// The <c>service.name</c> of logs, traces and metrics. Defaults to the host application name (the
    /// entry assembly name); <c>Lari:Observability:ServiceName</c> overrides it, for example <c>lari-api</c>.
    /// </summary>
    public string? ServiceName { get; set; }

    /// <summary>Value of <c>service.version</c>; defaults to the version of the entry assembly.</summary>
    public string? ServiceVersion { get; set; }

    /// <summary>OTLP endpoint of Alloy or a Collector (<c>Lari:Observability:Otlp:Endpoint</c>, falling back to <c>OpenTelemetry:Exporter:Otlp:Endpoint</c>).</summary>
    public Uri? OtlpEndpoint { get; set; }

    /// <summary>
    /// Endpoint of OTLP logs only (<c>Lari:Observability:Otlp:Logs:Endpoint</c>); when null <see cref="OtlpEndpoint"/> applies.
    /// </summary>
    public Uri? OtlpLogsEndpoint { get; set; }

    /// <summary>
    /// Endpoint of OTLP traces only (<c>Lari:Observability:Otlp:Traces:Endpoint</c>), for example Tempo directly;
    /// when null <see cref="OtlpEndpoint"/> applies.
    /// </summary>
    public Uri? OtlpTracesEndpoint { get; set; }

    /// <summary>
    /// Endpoint of OTLP metrics only (<c>Lari:Observability:Otlp:Metrics:Endpoint</c>, used in <c>otlp</c> metrics mode);
    /// when null <see cref="OtlpEndpoint"/> applies.
    /// </summary>
    public Uri? OtlpMetricsEndpoint { get; set; }

    /// <summary>The endpoint OTLP logs use: <see cref="OtlpLogsEndpoint"/> or else <see cref="OtlpEndpoint"/>.</summary>
    public Uri? EffectiveLogsEndpoint => OtlpLogsEndpoint ?? OtlpEndpoint;

    /// <summary>The endpoint traces use: <see cref="OtlpTracesEndpoint"/> or else <see cref="OtlpEndpoint"/>.</summary>
    public Uri? EffectiveTracesEndpoint => OtlpTracesEndpoint ?? OtlpEndpoint;

    /// <summary>The endpoint metrics use in <c>otlp</c> mode: <see cref="OtlpMetricsEndpoint"/> or else <see cref="OtlpEndpoint"/>.</summary>
    public Uri? EffectiveMetricsEndpoint => OtlpMetricsEndpoint ?? OtlpEndpoint;

    /// <summary><c>grpc</c> (default) or <c>http/protobuf</c>.</summary>
    public string OtlpProtocol { get; set; } = ProtocolGrpc;

    /// <summary>True when OTLP logs (Path A) may be used; defaults to true when an endpoint is set.</summary>
    public bool OtlpLogsEnabled { get; set; } = true;

    /// <summary>
    /// Event properties the OTLP log sink does not export as attributes
    /// (<c>Lari:Observability:Otlp:Logs:ExcludedProperties</c>, a comma separated list or an array). Defaults to
    /// <c>RequestId</c> and <c>ConnectionId</c>; setting the key replaces the default (an empty value exports everything).
    /// </summary>
    public IList<string> OtlpLogExcludedProperties { get; set; } = [.. OtlpLogSinkOptions.DefaultExcludedProperties];

    /// <summary>
    /// Naming of the OTLP log attributes (<c>Lari:Observability:Otlp:Logs:PropertyNames</c>): <c>SnakeCase</c> (default) or
    /// <c>Preserve</c>. The Loki sink has its own key, <c>Logging:Loki:PropertyNames</c>.
    /// </summary>
    public LogPropertyNames OtlpLogPropertyNames { get; set; } = LogPropertyNames.SnakeCase;

    /// <summary>Head sampling ratio for traces, from 0 to 1 (default 1, i.e. 100 percent).</summary>
    public double TracesSamplingRatio { get; set; } = 1.0;

    /// <summary>
    /// The single metrics path (<c>Lari:Observability:Metrics:Mode</c>): <c>scrape</c> (default; the host maps a
    /// Prometheus endpoint and no OTLP metric exporter is created) or <c>otlp</c> (push to a collector).
    /// </summary>
    public LariMetricsMode MetricsMode { get; set; } = LariMetricsMode.Scrape;

    /// <summary>Trace-based exemplars on histograms (<c>Lari:Observability:Metrics:Exemplars</c>, default true).</summary>
    public bool MetricsExemplars { get; set; } = true;

    /// <summary>
    /// Fail startup instead of warning when the mode is <c>scrape</c> and the host declared no scrape endpoint
    /// (<c>Lari:Observability:Metrics:RequireScrapeEndpoint</c>, default false).
    /// </summary>
    public bool RequireScrapeEndpoint { get; set; }

    /// <summary>True when the host sets this in code to declare that it maps a Prometheus scrape endpoint. It is not read from configuration; hosts normally call <c>MarkLariScrapeEndpointMapped()</c>.</summary>
    public bool ScrapeEndpointEnabled { get; set; }

    /// <summary>
    /// HTTP handler of the log export (OTLP over <c>http/protobuf</c> and the direct Loki sink), set through
    /// <see cref="LariObservabilityExtensions.UseLariLogExportHandler"/>. Not read from configuration; meant for
    /// tests that inject a fake receiver. The sinks dispose it.
    /// </summary>
    public HttpMessageHandler? LogHttpMessageHandler { get; set; }

    /// <summary>True when the direct Loki sink (Path B) may be used.</summary>
    public bool LokiEnabled { get; set; } = true;

    /// <summary>Base URL of Loki (<c>Logging:Loki:Url</c>); empty means Path B is not configured.</summary>
    public Uri? LokiUrl { get; set; }

    /// <summary>
    /// Resource attributes shared by every signal: <c>service.name</c>, <c>service.version</c> and
    /// <c>deployment.environment</c>. Empty values are left out.
    /// </summary>
    public IDictionary<string, string> ResourceAttributes()
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(ServiceName)) attributes["service.name"] = ServiceName;
        if (!string.IsNullOrWhiteSpace(ServiceVersion)) attributes["service.version"] = ServiceVersion;
        if (!string.IsNullOrWhiteSpace(Environment)) attributes["deployment.environment"] = Environment;
        return attributes;
    }

    /// <summary>Whether OTLP logs are enabled and have an endpoint.</summary>
    public bool OtlpConfigured => EffectiveLogsEndpoint is not null && OtlpLogsEnabled;

    /// <summary>Whether the Loki sink is enabled and has a URL.</summary>
    public bool LokiConfigured => LokiUrl is not null && LokiEnabled;

    /// <summary>
    /// Reads the options from the configuration and validates them. Throws <see cref="InvalidOperationException"/> naming the key of an invalid value, never the value.
    /// </summary>
    public static LariObservabilityOptions FromConfiguration(IConfiguration configuration, string? defaultEnvironment = null, string? serviceName = null, string? defaultServiceVersion = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(SectionName);
        var options = new LariObservabilityOptions
        {
            Enabled = ReadBool(section, "Enabled", true),
            Environment = NullIfBlank(section["Environment"]) ?? defaultEnvironment,
            ServiceName = NullIfBlank(section["ServiceName"]) ?? NullIfBlank(serviceName),
            ServiceVersion = NullIfBlank(section["ServiceVersion"]) ?? defaultServiceVersion,
            OtlpProtocol = NullIfBlank(section["Otlp:Protocol"])?.ToLowerInvariant() ?? ProtocolGrpc,
            TracesSamplingRatio = ReadRatio(section, "Traces:SamplingRatio", 1.0),
        };

        var exportersDisabledLegacy = string.Equals(
            configuration["OpenTelemetry:Exporter:Otlp:Enabled"], "false", StringComparison.OrdinalIgnoreCase);
        var endpoint = NullIfBlank(section["Otlp:Endpoint"]);
        var endpointKey = $"{SectionName}:Otlp:Endpoint";
        if (endpoint is null && !exportersDisabledLegacy)
        {
            endpoint = NullIfBlank(configuration["OpenTelemetry:Exporter:Otlp:Endpoint"]);
            endpointKey = "OpenTelemetry:Exporter:Otlp:Endpoint";
        }

        options.OtlpEndpoint = ParseUrl(endpointKey, endpoint);
        options.OtlpLogsEndpoint = ParseUrl($"{SectionName}:Otlp:Logs:Endpoint", NullIfBlank(section["Otlp:Logs:Endpoint"]));
        options.OtlpTracesEndpoint = ParseUrl($"{SectionName}:Otlp:Traces:Endpoint", NullIfBlank(section["Otlp:Traces:Endpoint"]));
        options.OtlpMetricsEndpoint = ParseUrl($"{SectionName}:Otlp:Metrics:Endpoint", NullIfBlank(section["Otlp:Metrics:Endpoint"]));
        options.OtlpLogExcludedProperties = ReadList(section, "Otlp:Logs:ExcludedProperties") ?? options.OtlpLogExcludedProperties;
        options.OtlpLogsEnabled = ReadBool(section, "Otlp:Logs:Enabled", true);
        options.OtlpLogPropertyNames = LogPropertyNamesParser.Parse(section["Otlp:Logs:PropertyNames"], $"{SectionName}:Otlp:Logs:PropertyNames");

        options.MetricsMode = ReadMode(section);
        options.MetricsExemplars = ReadBool(section, "Metrics:Exemplars", true);
        options.RequireScrapeEndpoint = ReadBool(section, "Metrics:RequireScrapeEndpoint", false);

        options.LokiEnabled = ReadBool(configuration.GetSection("Logging:Loki"), "Enabled", true, "Logging:Loki");
        options.LokiUrl = ParseUrl("Logging:Loki:Url", NullIfBlank(configuration["Logging:Loki:Url"]));

        options.Validate();
        return options;
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> naming the key when a value is invalid, for example a protocol other than <c>grpc</c> or <c>http/protobuf</c>.
    /// </summary>
    public void Validate()
    {
        if (OtlpProtocol is not (ProtocolGrpc or ProtocolHttpProtobuf))
        {
            throw new InvalidOperationException(
                $"{SectionName}:Otlp:Protocol must be '{ProtocolGrpc}' or '{ProtocolHttpProtobuf}'.");
        }

        if (MetricsMode == LariMetricsMode.Otlp && ScrapeEndpointEnabled)
        {
            throw new InvalidOperationException(
                $"{SectionName}:Metrics:Mode is 'otlp' while the host declares a scrape endpoint. " +
                "Metrics have one path: set the mode to 'scrape' or disable the scrape endpoint so a series is not duplicated.");
        }

        if (double.IsNaN(TracesSamplingRatio) || TracesSamplingRatio < 0 || TracesSamplingRatio > 1)
            throw new InvalidOperationException($"{SectionName}:Traces:SamplingRatio must be between 0 and 1.");
    }

    internal static Uri? ParseUrl(string key, string? value)
    {
        if (value is null) return null;

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.Host))
        {
            throw new InvalidOperationException($"{key} must be an absolute http or https URL.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException(
                $"{key} must not contain credentials. Provide credentials through the secret mechanism of the host.");
        }

        return uri;
    }

    private static LariMetricsMode ReadMode(IConfigurationSection section)
    {
        var raw = NullIfBlank(section["Metrics:Mode"]);
        if (raw is null) return LariMetricsMode.Scrape;

        return raw.ToLowerInvariant() switch
        {
            "scrape" => LariMetricsMode.Scrape,
            "otlp" => LariMetricsMode.Otlp,
            _ => throw new InvalidOperationException($"{SectionName}:Metrics:Mode must be 'scrape' or 'otlp'."),
        };
    }

    private static bool ReadBool(IConfigurationSection section, string key, bool defaultValue, string? sectionName = null)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
        if (!bool.TryParse(raw, out var parsed))
            throw new InvalidOperationException($"{sectionName ?? SectionName}:{key} must be 'true' or 'false'.");
        return parsed;
    }

    private static List<string>? ReadList(IConfigurationSection section, string key)
    {
        var node = section.GetSection(key);
        var children = node.GetChildren().Select(static c => c.Value).Where(static v => !string.IsNullOrWhiteSpace(v)).ToList();
        var raw = node.Value;
        if (children.Count == 0 && raw is null) return null;

        var values = children.Concat((raw ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        return values.Select(static v => v!.Trim()).Distinct(StringComparer.Ordinal).ToList();
    }

    private static double ReadRatio(IConfigurationSection section, string key, double defaultValue)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
        if (!double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            throw new InvalidOperationException($"{SectionName}:{key} must be a number between 0 and 1.");
        return parsed;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
