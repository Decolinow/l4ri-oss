using System.Text.Json;
using Lari.AI.Observability.Logging.Sinks.Loki;
using Lari.AI.Observability.Logging.Sinks.Otlp;
using Serilog;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;

namespace Lari.AI.Observability.Contract.Tests;

/// <summary>Contract tests against a real Loki in a container (<c>LARI_OBS_CONTRACT=1</c>, Docker required).</summary>
[Trait("Category", ObsGate.ContractCategory)]
public class LokiContractTests
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    private static LokiSinkOptions Options(Uri url, string serviceName, LokiCompression compression) => new()
    {
        Url = url,
        ServiceName = serviceName,
        Environment = "contract",
        Compression = compression,
        BatchMaxWait = TimeSpan.FromMilliseconds(100),
        ShutdownTimeout = TimeSpan.FromSeconds(10),
    };

    [ContractFact]
    public async Task DirectSink_PushIsAcceptedAndQueryableWithLabelsAndStructuredMetadata()
    {
        await using var loki = await Containers.StartLokiAsync();
        using var query = new LokiQuery(loki.Base(3100));
        var since = DateTimeOffset.UtcNow.AddMinutes(-1);

        foreach (var compression in new[] { LokiCompression.Gzip, LokiCompression.None })
        {
            var service = SinkFactory.NewServiceName();
            using var counters = new SinkCounters();
            var sink = new LokiSink(
                Options(loki.Base(3100), service, compression),
                new LokiSinkDependencies { Meter = counters.Meter });
            var logger = SinkFactory.Logger(sink);

            logger
                .ForContext("TraceId", TraceId)
                .ForContext("tenant_id", "tenant-a")
                .ForContext("correlation_id", "corr-1")
                .Information("Run {RunId} completed in {Elapsed} ms", "run-42", 35);
            logger.Warning("Slow provider {Provider}", "openrouter");
            logger.Error(new InvalidOperationException("boom"), "Run failed");
            sink.Dispose();

            Assert.Equal(3, counters.Total("lari.logs.loki.sent"));
            Assert.Equal(0, counters.Total("lari.logs.loki.dropped"));

            var lines = await query.WaitForAsync($$"""{service_name="{{service}}"}""", 3, since);
            Assert.True(lines.Count == 3, $"{compression}: expected 3 lines, got {lines.Count}");

            var info = Assert.Single(lines, l => l.Labels["level"] == "info");
            Assert.Equal("contract", info.Labels["deployment_environment"]);
            Assert.DoesNotContain("tenant_id", info.Labels.Keys);
            Assert.DoesNotContain("trace_id", info.Labels.Keys);
            Assert.Equal("tenant-a", info.Metadata["tenant_id"]);
            Assert.Equal(TraceId, info.Metadata["trace_id"]);
            Assert.Equal("corr-1", info.Metadata["correlation_id"]);
            using var body = JsonDocument.Parse(info.Line);
            Assert.Equal("Run \"run-42\" completed in 35 ms", body.RootElement.GetProperty("message").GetString());
            Assert.Equal(35, body.RootElement.GetProperty("Elapsed").GetInt32());

            Assert.Single(lines, l => l.Labels["level"] == "warn");
            var error = Assert.Single(lines, l => l.Labels["level"] == "error");
            Assert.Contains("boom", error.Line);

            // Structured metadata is filterable without being a label.
            var filtered = await query.QueryAsync($$"""{service_name="{{service}}"} | tenant_id="tenant-a" """, since);
            Assert.Single(filtered);
        }
    }

    [ContractFact]
    public async Task DirectSink_RejectedSampleIsDroppedAndCountedNotRetried()
    {
        await using var loki = await Containers.StartLokiAsync();
        using var counters = new SinkCounters();
        var sink = new LokiSink(
            Options(loki.Base(3100), SinkFactory.NewServiceName(), LokiCompression.Gzip),
            new LokiSinkDependencies { Meter = counters.Meter });

        // Older than reject_old_samples_max_age: Loki answers 400, which is not retryable.
        sink.Emit(new LogEvent(
            DateTimeOffset.UtcNow.AddDays(-30),
            LogEventLevel.Information,
            null,
            new MessageTemplate("too old", []),
            []));
        sink.Dispose();

        Assert.Equal(0, counters.Total("lari.logs.loki.sent"));
        Assert.Equal(1, counters.Total("lari.logs.loki.dropped:rejected"));
        Assert.Equal(0, counters.Total("lari.logs.loki.retries"));
    }

    [ContractFact]
    public async Task OtlpSink_LogsReachLokiThroughItsNativeOtlpEndpoint()
    {
        await using var loki = await Containers.StartLokiAsync();
        using var query = new LokiQuery(loki.Base(3100));
        var since = DateTimeOffset.UtcNow.AddMinutes(-1);
        var service = SinkFactory.NewServiceName();

        var logger = new LoggerConfiguration()
            .AddOtlpLogSink(new OtlpLogSinkOptions
            {
                // Loki serves OTLP logs at /otlp/v1/logs; the HTTP exporter uses a path it is given as is.
                Endpoint = new Uri(loki.Base(3100), "/otlp/v1/logs"),
                Protocol = OtlpLogSinkOptions.ProtocolHttpProtobuf,
                BufferingTimeLimit = TimeSpan.FromMilliseconds(100),
                ResourceAttributes = new Dictionary<string, string>
                {
                    ["service.name"] = service,
                    ["service.version"] = "1.2.3",
                    ["deployment.environment"] = "contract",
                },
            })
            .CreateLogger();

        logger.ForContext("tenant_id", "tenant-a").Warning("Provider {Provider} is slow", "openrouter");
        await Task.Run(logger.Dispose);

        var lines = await query.WaitForAsync($$"""{service_name="{{service}}"}""", 1, since);
        var line = Assert.Single(lines);
        Assert.Contains("openrouter", line.Line);
        Assert.Equal("contract", line.Labels["deployment_environment"]);
    }
}
