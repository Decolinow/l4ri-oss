using System.Diagnostics;
using System.Net;
using System.Text;
using Lari.AI.Observability.Logging.Context;
using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Sinks.OpenTelemetry;
using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Otlp.Tests;

internal sealed class FakeOtlpReceiver : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<(Uri? Uri, byte[] Body)> _requests = [];
    private readonly List<IReadOnlyDictionary<string, string>> _headers = [];
    private readonly TaskCompletionSource? _hold;
    private int _rejected;

    public FakeOtlpReceiver(TaskCompletionSource? hold = null) => _hold = hold;

    /// <summary>When set, a request without this header value (name, value) is answered 401 and counted in <see cref="Rejected"/>.</summary>
    public (string Name, string Value)? RequiredHeader { get; init; }

    public int Rejected => Volatile.Read(ref _rejected);

    /// <summary>The headers of every request, in order.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>> RequestHeaders
    {
        get
        {
            lock (_gate) return _headers.ToArray();
        }
    }

    public IReadOnlyList<(Uri? Uri, byte[] Body)> Requests
    {
        get
        {
            lock (_gate) return _requests.ToArray();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            _requests.Add((request.RequestUri, body));
            _headers.Add(headers);
        }

        if (RequiredHeader is { } required
            && !(headers.TryGetValue(required.Name, out var got) && got == required.Value))
        {
            Interlocked.Increment(ref _rejected);
            return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new ByteArrayContent([]) };
        }

        if (_hold is not null) await _hold.Task.WaitAsync(cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
    }
}

internal static class Bytes
{
    public static bool Contains(IEnumerable<(Uri? Uri, byte[] Body)> requests, string text) =>
        requests.Any(r => r.Body.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0);

    public static bool Contains(IEnumerable<(Uri? Uri, byte[] Body)> requests, byte[] needle) =>
        requests.Any(r => r.Body.AsSpan().IndexOf(needle) >= 0);

    public static int Count(IEnumerable<(Uri? Uri, byte[] Body)> requests, string text)
    {
        var needle = Encoding.UTF8.GetBytes(text);
        var total = 0;
        foreach (var (_, body) in requests)
        {
            var span = body.AsSpan();
            int at;
            while ((at = span.IndexOf(needle)) >= 0)
            {
                total++;
                span = span[(at + needle.Length)..];
            }
        }

        return total;
    }
}

public class OtlpSinkTests
{
    private sealed class FixedProvider(string? tenant) : ILogContextProvider
    {
        public string? GetTenantId() => tenant;
    }

    private static OtlpLogSinkOptions Options(FakeOtlpReceiver receiver, Action<OtlpLogSinkOptions>? configure = null)
    {
        var options = new OtlpLogSinkOptions
        {
            Endpoint = new Uri("http://alloy.test:4318"),
            Protocol = OtlpLogSinkOptions.ProtocolHttpProtobuf,
            HttpMessageHandler = receiver,
            ResourceAttributes = new Dictionary<string, string>
            {
                ["service.name"] = "Lari.AI.Api",
                ["service.version"] = "1.2.3",
                ["deployment.environment"] = "test",
            },
        };
        configure?.Invoke(options);
        return options;
    }

    private static Serilog.Core.Logger CreateLogger(OtlpLogSinkOptions options, string? tenant)
    {
        return LariLoggingExtensions.CreateLariLogger(
            new ConfigurationBuilder().Build(),
            "Lari.AI.Api",
            sinks => sinks.AddOtlpLogSink(options),
            enrichers => enrichers.Enrich.With(new TenantIdEnricher(new FixedProvider(tenant))));
    }

    private static Activity StartTrace(out ActivityListener listener)
    {
        listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var source = new ActivitySource("Lari.AI.Observability.Otlp.Tests");
        return source.StartActivity("request")!;
    }

    [Fact]
    public void LogInsideATracedRequest_CarriesTraceSpanTenantAndCorrelationIds()
    {
        var receiver = new FakeOtlpReceiver();
        var logger = CreateLogger(Options(receiver), "tenant-a");
        using var activity = StartTrace(out var listener);
        using (listener)
        {
            using (Serilog.Context.LogContext.PushProperty("correlation_id", "corr-42"))
            {
                logger.Information("Handled {Route}", "/api/runs");
            }
        }

        logger.Dispose();

        var requests = receiver.Requests;
        Assert.NotEmpty(requests);
        Assert.Equal("/v1/logs", requests[0].Uri!.AbsolutePath);
        Assert.True(Bytes.Contains(requests, "tenant_id"));
        Assert.True(Bytes.Contains(requests, "tenant-a"));
        Assert.True(Bytes.Contains(requests, "correlation_id"));
        Assert.True(Bytes.Contains(requests, "corr-42"));
        Assert.True(Bytes.Contains(requests, Convert.FromHexString(activity.TraceId.ToHexString())));
        Assert.True(Bytes.Contains(requests, Convert.FromHexString(activity.SpanId.ToHexString())));
        Assert.True(Bytes.Contains(requests, "/api/runs"));
    }

    [Fact]
    public void LogWithoutATenant_HasNoTenantAttributeAtAll()
    {
        var receiver = new FakeOtlpReceiver();
        var logger = CreateLogger(Options(receiver), null);

        logger.Information("No tenant here");
        logger.Dispose();

        Assert.True(Bytes.Contains(receiver.Requests, "No tenant here"));
        Assert.False(Bytes.Contains(receiver.Requests, "tenant_id"));
    }

    [Fact]
    public void DefaultExclusions_DropAspNetNoiseAndTheSerilogTraceDuplicates()
    {
        var receiver = new FakeOtlpReceiver();
        var logger = CreateLogger(Options(receiver), "tenant-a");
        using var activity = StartTrace(out var listener);
        using (listener)
        {
            logger.ForContext("RequestId", "0HN-req-1").ForContext("ConnectionId", "0HN-conn-1").ForContext("Route", "/api/runs")
                .Information("Handled {Outcome}", "ok");
        }

        logger.Dispose();

        var requests = receiver.Requests;
        Assert.True(Bytes.Contains(requests, "Handled"));
        Assert.False(Bytes.Contains(requests, "RequestId"));
        Assert.False(Bytes.Contains(requests, "0HN-req-1"));
        Assert.False(Bytes.Contains(requests, "ConnectionId"));
        Assert.False(Bytes.Contains(requests, "0HN-conn-1"));
        Assert.False(Bytes.Contains(requests, "TraceId"));
        Assert.False(Bytes.Contains(requests, "SpanId"));
        // The native fields, the context and the useful properties stay.
        Assert.True(Bytes.Contains(requests, Convert.FromHexString(activity.TraceId.ToHexString())));
        Assert.True(Bytes.Contains(requests, Convert.FromHexString(activity.SpanId.ToHexString())));
        Assert.True(Bytes.Contains(requests, "source_context") || Bytes.Contains(requests, "route"));
        Assert.True(Bytes.Contains(requests, "route"));
        Assert.True(Bytes.Contains(requests, "tenant_id"));
        Assert.True(Bytes.Contains(requests, "outcome"));
    }

    [Fact]
    public void WithoutATrace_TheSerilogTraceIdPropertyIsKept()
    {
        var receiver = new FakeOtlpReceiver();
        var logger = CreateLogger(Options(receiver), null);

        logger.ForContext("TraceId", "manual-trace").Information("no activity");
        logger.Dispose();

        Assert.True(Bytes.Contains(receiver.Requests, "manual-trace"));
    }

    [Fact]
    public void DropDuplicateTraceProperties_CanBeTurnedOff()
    {
        var receiver = new FakeOtlpReceiver();
        var logger = CreateLogger(Options(receiver, o => o.DropDuplicateTraceProperties = false), null);
        using var activity = StartTrace(out var listener);
        using (listener)
        {
            logger.Information("traced");
        }

        logger.Dispose();

        Assert.True(Bytes.Contains(receiver.Requests, "trace_id"));
        Assert.True(Bytes.Contains(receiver.Requests, "span_id"));
    }

    [Fact]
    public void ExcludedProperties_ReplaceTheDefaultsAndCanKeepEverythingElse()
    {
        var receiver = new FakeOtlpReceiver();
        var logger = CreateLogger(Options(receiver, o => o.ExcludedProperties = ["Secretish"]), null);

        logger.ForContext("RequestId", "0HN-req-2").ForContext("Secretish", "internal-value").Information("custom exclusions");
        logger.Dispose();

        Assert.True(Bytes.Contains(receiver.Requests, "request_id"));
        Assert.True(Bytes.Contains(receiver.Requests, "0HN-req-2"));
        Assert.False(Bytes.Contains(receiver.Requests, "Secretish") || Bytes.Contains(receiver.Requests, "secretish"));
        Assert.False(Bytes.Contains(receiver.Requests, "internal-value"));
    }

    [Fact]
    public void EmptyExcludedProperties_ExportEveryProperty()
    {
        var receiver = new FakeOtlpReceiver();
        var logger = CreateLogger(Options(receiver, o => o.ExcludedProperties = []), null);

        logger.ForContext("ConnectionId", "0HN-conn-3").Information("all properties");
        logger.Dispose();

        Assert.True(Bytes.Contains(receiver.Requests, "0HN-conn-3"));
    }

    [Fact]
    public void FilteringHappensAfterRedaction()
    {
        var receiver = new FakeOtlpReceiver();
        var logger = CreateLogger(Options(receiver), null);

        logger.ForContext("RequestId", "maria@example.com").Information("Mail to {Address} {Password}", "maria@example.com", "hunter2");
        logger.Dispose();

        Assert.False(Bytes.Contains(receiver.Requests, "maria@example.com"));
        Assert.False(Bytes.Contains(receiver.Requests, "hunter2"));
        Assert.False(Bytes.Contains(receiver.Requests, "RequestId"));
        Assert.True(Bytes.Contains(receiver.Requests, "address"));
    }

    [Fact]
    public void ResourceAttributes_AreSentWithEveryExport()
    {
        var receiver = new FakeOtlpReceiver();
        var logger = CreateLogger(Options(receiver), null);

        logger.Information("hello");
        logger.Dispose();

        Assert.True(Bytes.Contains(receiver.Requests, "service.name"));
        Assert.True(Bytes.Contains(receiver.Requests, "Lari.AI.Api"));
        Assert.True(Bytes.Contains(receiver.Requests, "service.version"));
        Assert.True(Bytes.Contains(receiver.Requests, "1.2.3"));
        Assert.True(Bytes.Contains(receiver.Requests, "deployment.environment"));
    }

    [Fact]
    public void RedactionRunsBeforeTheOtlpSink()
    {
        var receiver = new FakeOtlpReceiver();
        var logger = CreateLogger(Options(receiver), null);

        logger.Information("Mail to {Address} with {Password}", "maria@example.com", "hunter2");
        logger.Dispose();

        Assert.True(Bytes.Contains(receiver.Requests, "Mail to"));
        Assert.False(Bytes.Contains(receiver.Requests, "maria@example.com"));
        Assert.False(Bytes.Contains(receiver.Requests, "hunter2"));
    }

    [Fact]
    public async Task SlowCollector_NeverBlocksTheCallerAndTheQueueIsBounded()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = new FakeOtlpReceiver(hold);
        var options = Options(receiver, o =>
        {
            o.QueueLimit = 10;
            o.BatchSizeLimit = 5;
            o.BufferingTimeLimit = TimeSpan.FromMilliseconds(50);
        });
        var logger = CreateLogger(options, null);

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 2_000; i++) logger.Information("overflow-event {Index}", i);
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "emitting never waits for the collector");

        hold.SetResult();
        await Task.Run(logger.Dispose);

        var exported = Bytes.Count(receiver.Requests, "overflow-event");
        Assert.True(exported < 500, "events beyond the queue are dropped, exported " + exported);
    }

    [Fact]
    public void FailingCollector_NeverThrowsIntoTheCaller()
    {
        var logger = CreateLogger(
            new OtlpLogSinkOptions
            {
                Endpoint = new Uri("http://127.0.0.1:1"),
                Protocol = OtlpLogSinkOptions.ProtocolHttpProtobuf,
                BufferingTimeLimit = TimeSpan.FromMilliseconds(20),
            },
            null);

        logger.Information("nobody is listening");
        logger.Dispose();
    }

    [Fact]
    public void Apply_MapsBatchingProtocolResourceAndIncludedData()
    {
        var options = new OtlpLogSinkOptions
        {
            Endpoint = new Uri("http://alloy:4317"),
            Protocol = OtlpLogSinkOptions.ProtocolGrpc,
            QueueLimit = 123,
            BatchSizeLimit = 7,
            BufferingTimeLimit = TimeSpan.FromSeconds(3),
            ResourceAttributes = new Dictionary<string, string> { ["service.name"] = "x" },
        };
        var sink = new BatchedOpenTelemetrySinkOptions();

        OtlpLoggingExtensions.Apply(sink, options);

        Assert.Equal("http://alloy:4317", sink.Endpoint);
        Assert.Equal(OtlpProtocol.Grpc, sink.Protocol);
        Assert.Equal(123, sink.BatchingOptions.QueueLimit);
        Assert.Equal(7, sink.BatchingOptions.BatchSizeLimit);
        Assert.Equal(TimeSpan.FromSeconds(3), sink.BatchingOptions.BufferingTimeLimit);
        Assert.Equal("x", sink.ResourceAttributes["service.name"]);
        Assert.True(sink.IncludedData.HasFlag(IncludedData.TraceIdField));
        Assert.True(sink.IncludedData.HasFlag(IncludedData.SpanIdField));
    }

    [Theory]
    [InlineData("grpc", "http://alloy:4317", "http://alloy:4317")]
    [InlineData("grpc", "http://alloy:4317/", "http://alloy:4317")]
    [InlineData("http/protobuf", "http://alloy:4318", "http://alloy:4318/v1/logs")]
    [InlineData("http/protobuf", "http://alloy:4318/", "http://alloy:4318/v1/logs")]
    [InlineData("http/protobuf", "http://alloy:4318/custom/v1/logs", "http://alloy:4318/custom/v1/logs")]
    public void Endpoint_GetsTheLogsPathOnlyWhenTheProtocolNeedsIt(string protocol, string endpoint, string expected)
    {
        var options = new OtlpLogSinkOptions { Endpoint = new Uri(endpoint), Protocol = protocol };

        Assert.Equal(expected, options.ResolveEndpoint());
    }

    [Fact]
    public void Validation_RequiresAnEndpoint()
    {
        Assert.Throws<InvalidOperationException>(() => new OtlpLogSinkOptions().Validate());
    }

    [Theory]
    [InlineData("udp")]
    [InlineData("")]
    public void Validation_RejectsUnknownProtocols(string protocol)
    {
        var options = new OtlpLogSinkOptions { Endpoint = new Uri("http://a:1"), Protocol = protocol };

        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public void Validation_RejectsCredentialsInTheEndpointWithoutPrintingThem()
    {
        var options = new OtlpLogSinkOptions { Endpoint = new Uri("http://user:hunter2@alloy:4317") };

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);

        Assert.DoesNotContain("hunter2", ex.Message);
    }

    [Fact]
    public void Validation_RejectsNonHttpSchemesAndNonPositiveLimits()
    {
        Assert.Throws<InvalidOperationException>(() => new OtlpLogSinkOptions { Endpoint = new Uri("ftp://a") }.Validate());
        Assert.Throws<InvalidOperationException>(() => new OtlpLogSinkOptions { Endpoint = new Uri("http://a"), QueueLimit = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new OtlpLogSinkOptions { Endpoint = new Uri("http://a"), BatchSizeLimit = -1 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new OtlpLogSinkOptions { Endpoint = new Uri("http://a"), BufferingTimeLimit = TimeSpan.Zero }.Validate());
    }
}
