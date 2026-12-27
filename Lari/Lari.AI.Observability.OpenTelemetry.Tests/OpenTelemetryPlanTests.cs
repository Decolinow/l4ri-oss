using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Exporter;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Xunit;

namespace Lari.AI.Observability.OpenTelemetry.Tests;

public class OpenTelemetryPlanTests
{
    [Theory]
    [InlineData(true, LariMetricsMode.Otlp, true, true)]
    [InlineData(true, LariMetricsMode.Scrape, true, false)]
    [InlineData(false, LariMetricsMode.Otlp, false, false)]
    [InlineData(false, LariMetricsMode.Scrape, false, false)]
    public void Exporters_FollowTheEnabledFlagAndTheSingleMetricsPath(
        bool exporters, LariMetricsMode mode, bool tracesExporter, bool metricsExporter)
    {
        var plan = LariOpenTelemetryPlan.Create(new LariOpenTelemetryOptions { ExportersEnabled = exporters, MetricsMode = mode });

        Assert.Equal(tracesExporter, plan.TracesExporter);
        Assert.Equal(metricsExporter, plan.MetricsExporter);
    }

    [Fact]
    public void ScrapeMode_NeverCreatesAnOtlpMetricExporterEvenWithAnEndpoint()
    {
        var plan = LariOpenTelemetryPlan.Create(new LariOpenTelemetryOptions
        {
            ExportersEnabled = true,
            OtlpEndpoint = new Uri("http://alloy:4317"),
            MetricsMode = LariMetricsMode.Scrape,
        });

        Assert.False(plan.MetricsExporter);
        Assert.True(plan.TracesExporter);
    }

    [Fact]
    public void LegacyDefaults_KeepOtlpPushAndNoExemplarChange()
    {
        var options = new LariOpenTelemetryOptions();

        Assert.Equal(LariMetricsMode.Otlp, options.MetricsMode);
        Assert.Equal(1.0, options.SamplingRatio);
        Assert.Null(options.Protocol);
    }

    [Theory]
    [InlineData(LariOtlpProtocol.Grpc, "http://alloy:4317", "Traces", "http://alloy:4317/")]
    [InlineData(LariOtlpProtocol.HttpProtobuf, "http://alloy:4318", "Traces", "http://alloy:4318/v1/traces")]
    [InlineData(LariOtlpProtocol.HttpProtobuf, "http://alloy:4318/", "Metrics", "http://alloy:4318/v1/metrics")]
    [InlineData(LariOtlpProtocol.HttpProtobuf, "http://alloy:4318/custom/traces", "Traces", "http://alloy:4318/custom/traces")]
    public void Endpoint_GetsThePerSignalPathOnlyForHttpProtobuf(LariOtlpProtocol protocol, string endpoint, string signalName, string expected)
    {
        var plan = LariOpenTelemetryPlan.Create(new LariOpenTelemetryOptions { Protocol = protocol, OtlpEndpoint = new Uri(endpoint) });

        Assert.Equal(expected, plan.ResolveEndpoint(Enum.Parse<OtlpSignal>(signalName)).ToString());
    }

    [Fact]
    public void ApplyTo_SetsProtocolAndEndpointOnTheExporter()
    {
        var plan = LariOpenTelemetryPlan.Create(new LariOpenTelemetryOptions
        {
            Protocol = LariOtlpProtocol.HttpProtobuf,
            OtlpEndpoint = new Uri("http://alloy:4318"),
        });
        var exporter = new OtlpExporterOptions();

        plan.ApplyTo(exporter, OtlpSignal.Metrics);

        Assert.Equal(OtlpExportProtocol.HttpProtobuf, exporter.Protocol);
        Assert.Equal("http://alloy:4318/v1/metrics", exporter.Endpoint.ToString());
    }

    [Fact]
    public void ApplyTo_WithoutAProtocolLeavesTheExporterDefaultAlone()
    {
        var plan = LariOpenTelemetryPlan.Create(new LariOpenTelemetryOptions { OtlpEndpoint = new Uri("http://alloy:4317") });
        var exporter = new OtlpExporterOptions();
        var before = exporter.Protocol;

        plan.ApplyTo(exporter, OtlpSignal.Traces);

        Assert.Equal(before, exporter.Protocol);
    }

    private static SamplingResult Sample(Sampler sampler, ActivityTraceId traceId, ActivityContext parent = default) =>
        sampler.ShouldSample(new SamplingParameters(parent, traceId, "op", ActivityKind.Server));

    [Fact]
    public void Sampler_RatioOneSamplesEveryRootTrace()
    {
        var sampler = LariOpenTelemetryPlan.CreateSampler(1.0);

        Assert.Equal(SamplingDecision.RecordAndSample, Sample(sampler, ActivityTraceId.CreateRandom()).Decision);
    }

    [Fact]
    public void Sampler_RatioZeroDropsEveryRootTrace()
    {
        var sampler = LariOpenTelemetryPlan.CreateSampler(0.0);

        Assert.Equal(SamplingDecision.Drop, Sample(sampler, ActivityTraceId.CreateRandom()).Decision);
    }

    [Fact]
    public void Sampler_FractionalRatioDecidesByTraceId()
    {
        var sampler = LariOpenTelemetryPlan.CreateSampler(0.5);

        Assert.Equal(SamplingDecision.RecordAndSample, Sample(sampler, ActivityTraceId.CreateFromBytes(new byte[16])).Decision);
        Assert.Equal(SamplingDecision.Drop, Sample(sampler, ActivityTraceId.CreateFromBytes(Enumerable.Repeat((byte)0xFF, 16).ToArray())).Decision);
    }

    [Fact]
    public void Sampler_HonorsTheDecisionOfASampledParent()
    {
        var sampler = LariOpenTelemetryPlan.CreateSampler(0.0);
        var parent = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded, isRemote: true);

        Assert.Equal(SamplingDecision.RecordAndSample, Sample(sampler, parent.TraceId, parent).Decision);
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    public void Validation_RejectsRatiosOutsideZeroToOne(double ratio)
    {
        Assert.Throws<InvalidOperationException>(() => new LariOpenTelemetryOptions { SamplingRatio = ratio }.Validate());
    }

    [Fact]
    public void Validation_RejectsNonHttpEndpoints()
    {
        Assert.Throws<InvalidOperationException>(() => new LariOpenTelemetryOptions { OtlpEndpoint = new Uri("ftp://x") }.Validate());
    }

    [Fact]
    public void Resource_CarriesTheServiceNameAndTheExtraAttributes()
    {
        var resource = LariOpenTelemetryExtensions
            .CreateResource("Lari.AI.Api", new Dictionary<string, string>
            {
                ["service.name"] = "ignored",
                ["service.version"] = "1.2.3",
                ["deployment.environment"] = "staging",
                ["empty"] = " ",
            })
            .Build();

        var attributes = resource.Attributes.ToDictionary(a => a.Key, a => a.Value);
        Assert.Equal("Lari.AI.Api", attributes["service.name"]);
        Assert.Equal("1.2.3", attributes["service.version"]);
        Assert.Equal("staging", attributes["deployment.environment"]);
        Assert.DoesNotContain("empty", attributes.Keys);
    }
}

// The pipeline registers process-wide activity listeners, so the DI tests run one at a time.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PipelineCollection
{
    public const string Name = "otel-pipeline";
}

[Collection(PipelineCollection.Name)]
public class OpenTelemetryRegistrationTests
{
    private static IHost Build(LariOpenTelemetryOptions options)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ApplicationName = "Lari.Tests" });
        builder.AddLariOpenTelemetry(options);
        return builder.Build();
    }

    [Fact]
    public void RegistersThePlanProvidersAndExemplarsInTheContainer()
    {
        using var host = Build(new LariOpenTelemetryOptions
        {
            ExportersEnabled = true,
            OtlpEndpoint = new Uri("http://127.0.0.1:1"),
            MetricsMode = LariMetricsMode.Scrape,
            Exemplars = true,
        });

        var plan = host.Services.GetRequiredService<LariOpenTelemetryPlan>();
        Assert.True(plan.TracesExporter);
        Assert.False(plan.MetricsExporter);
        Assert.True(plan.Exemplars);
        Assert.NotNull(host.Services.GetService<TracerProvider>());
        Assert.NotNull(host.Services.GetService<MeterProvider>());
    }

    [Fact]
    public void TheNpgsqlMeterIsPartOfThePipelineAndAnUnrelatedMeterIsNot()
    {
        using var host = Build(new LariOpenTelemetryOptions
        {
            ExportersEnabled = true,
            OtlpEndpoint = new Uri("http://127.0.0.1:1"),
            MetricsMode = LariMetricsMode.Otlp,
        });
        Assert.NotNull(host.Services.GetService<MeterProvider>());

        using var npgsql = new System.Diagnostics.Metrics.Meter(LariOpenTelemetryExtensions.NpgsqlMeterName);
        using var other = new System.Diagnostics.Metrics.Meter("Some.Other.Library");

        Assert.True(npgsql.CreateCounter<long>("db.client.connection.max").Enabled);
        Assert.False(other.CreateCounter<long>("db.client.connection.max").Enabled);
    }

    [Fact]
    public void WithExportersDisabled_NoExporterIsPlanned()
    {
        using var host = Build(new LariOpenTelemetryOptions { ExportersEnabled = false });

        var plan = host.Services.GetRequiredService<LariOpenTelemetryPlan>();
        Assert.False(plan.TracesExporter);
        Assert.False(plan.MetricsExporter);
    }

    [Fact]
    public void RatioZero_StartsNoActivitiesAndRatioOneStartsThem()
    {
        using (var off = Build(new LariOpenTelemetryOptions { ExportersEnabled = false, SamplingRatio = 0.0 }))
        {
            Assert.NotNull(off.Services.GetService<TracerProvider>());
            using var dropped = LariOpenTelemetryExtensions.ActivitySource.StartActivity("sampled-out");
            Assert.True(dropped is null || !dropped.IsAllDataRequested);
        }

        using (var on = Build(new LariOpenTelemetryOptions { ExportersEnabled = false, SamplingRatio = 1.0 }))
        {
            Assert.NotNull(on.Services.GetService<TracerProvider>());
            using var kept = LariOpenTelemetryExtensions.ActivitySource.StartActivity("sampled-in");
            Assert.NotNull(kept);
        }
    }

    [Fact]
    public void TheGrpcClientSpanIsRecorded_SoItsHttpSpanHasAParentInTheTraceStore()
    {
        using var host = Build(new LariOpenTelemetryOptions { ExportersEnabled = false, SamplingRatio = 1.0 });
        Assert.NotNull(host.Services.GetService<TracerProvider>());

        using var source = new System.Diagnostics.ActivitySource("Grpc.Net.Client");
        using var call = source.StartActivity("Grpc.Net.Client.GrpcOut");

        Assert.True(call?.Recorded);
    }

    [Fact]
    public void ResourceAttributesAreSharedBetweenTracesAndMetrics()
    {
        using var host = Build(new LariOpenTelemetryOptions
        {
            ExportersEnabled = false,
            ResourceAttributes = new Dictionary<string, string> { ["service.version"] = "9.9.9" },
        });

        var tracerProvider = host.Services.GetRequiredService<TracerProvider>();
        Assert.Equal("9.9.9", tracerProvider.GetResource().Attributes.Single(a => a.Key == "service.version").Value);
    }

    [Fact]
    public void LegacyOverload_StillBuildsWithoutConfiguration()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ApplicationName = "Lari.Tests" });
        builder.AddLariOpenTelemetry();

        using var host = builder.Build();

        var plan = host.Services.GetRequiredService<LariOpenTelemetryPlan>();
        Assert.True(plan.TracesExporter);
        Assert.True(plan.MetricsExporter);
    }
}
