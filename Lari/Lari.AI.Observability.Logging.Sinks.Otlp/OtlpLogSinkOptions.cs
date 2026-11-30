using Lari.AI.Observability.Logging.Naming;

namespace Lari.AI.Observability.Logging.Sinks.Otlp;

/// <summary>Options of the OTLP log sink (Path A).</summary>
public sealed class OtlpLogSinkOptions
{
    /// <summary>Value of the protocol setting for gRPC.</summary>
    public const string ProtocolGrpc = "grpc";
    /// <summary>Value of the protocol setting for HTTP with protobuf.</summary>
    public const string ProtocolHttpProtobuf = "http/protobuf";
    /// <summary>Path appended to the endpoint for the HTTP protocol.</summary>
    public const string LogsPath = "/v1/logs";

    /// <summary>OTLP endpoint of Alloy or a Collector, for example <c>http://alloy:4317</c> (gRPC) or <c>http://alloy:4318</c> (HTTP).</summary>
    public Uri? Endpoint { get; set; }

    /// <summary><c>grpc</c> (default) or <c>http/protobuf</c>.</summary>
    public string Protocol { get; set; } = ProtocolGrpc;

    /// <summary>Resource attributes, the same set as the traces of the host (<c>service.name</c>, <c>service.version</c>, <c>deployment.environment</c>).</summary>
    public IDictionary<string, string> ResourceAttributes { get; set; } = new Dictionary<string, string>();

    /// <summary>
    /// Request headers sent with every export (authentication of a hosted collector), usually from
    /// <see cref="OtlpHeaderParser.Read(Func{string, string?})"/>. Values are secrets and are never logged.
    /// </summary>
    public IDictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();

    /// <summary>Largest number of events waiting for export; events beyond it are dropped (default 10,000).</summary>
    public int QueueLimit { get; set; } = 10_000;

    /// <summary>Events per export request (default 512).</summary>
    public int BatchSizeLimit { get; set; } = 512;

    /// <summary>Longest wait before a partial batch is exported (default 2 s).</summary>
    public TimeSpan BufferingTimeLimit { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Event properties that are not exported as log attributes (default <see cref="DefaultExcludedProperties"/>: ASP.NET request noise).</summary>
    public IList<string> ExcludedProperties { get; set; } = [.. DefaultExcludedProperties];

    /// <summary>
    /// Drop the Serilog <c>TraceId</c> and <c>SpanId</c> properties of an event that already carries the native
    /// OTLP <c>trace_id</c> and <c>span_id</c> (default true). An event without a trace keeps them.
    /// </summary>
    public bool DropDuplicateTraceProperties { get; set; } = true;

    /// <summary>Naming of the exported attributes: <c>SnakeCase</c> (default) or <c>Preserve</c> (<c>Lari:Observability:Otlp:Logs:PropertyNames</c>).</summary>
    public LogPropertyNames PropertyNames { get; set; } = LogPropertyNames.SnakeCase;

    /// <summary>
    /// Properties dropped by default: <c>RequestId</c> and <c>ConnectionId</c> (request noise) and <c>service.version</c> and
    /// <c>deployment.environment</c>, which the exporter already sends as resource attributes.
    /// </summary>
    public static IReadOnlyList<string> DefaultExcludedProperties { get; } = ["RequestId", "ConnectionId", "service.version", "deployment.environment"];

    /// <summary>Handler for the HTTP protocol (tests and custom TLS). Ignored for gRPC.</summary>
    public HttpMessageHandler? HttpMessageHandler { get; set; }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> when the endpoint is missing, is not an http or https URL or carries credentials, when the protocol is not <c>grpc</c> or <c>http/protobuf</c>, or when the queue limit is not positive.
    /// </summary>
    public void Validate()
    {
        if (Endpoint is null) throw new InvalidOperationException("The OTLP log endpoint is required.");
        if (Protocol is not (ProtocolGrpc or ProtocolHttpProtobuf))
            throw new InvalidOperationException($"The OTLP log protocol must be '{ProtocolGrpc}' or '{ProtocolHttpProtobuf}'.");
        if (Endpoint.Scheme != Uri.UriSchemeHttp && Endpoint.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("The OTLP log endpoint must be an http or https URL.");
        if (!string.IsNullOrEmpty(Endpoint.UserInfo))
            throw new InvalidOperationException("The OTLP log endpoint must not contain credentials.");
        if (QueueLimit <= 0) throw new InvalidOperationException("The OTLP log queue limit must be positive.");
        if (BatchSizeLimit <= 0) throw new InvalidOperationException("The OTLP log batch size must be positive.");
        if (BufferingTimeLimit <= TimeSpan.Zero) throw new InvalidOperationException("The OTLP log buffering time must be positive.");
    }

    /// <summary>The endpoint the exporter calls: gRPC uses it as given, HTTP needs the <c>/v1/logs</c> path.</summary>
    internal string ResolveEndpoint()
    {
        var endpoint = Endpoint!;
        if (Protocol == ProtocolGrpc) return endpoint.ToString().TrimEnd('/');

        var path = endpoint.AbsolutePath;
        if (path is "" or "/") return endpoint.GetLeftPart(UriPartial.Authority) + LogsPath;
        return endpoint.ToString();
    }
}
