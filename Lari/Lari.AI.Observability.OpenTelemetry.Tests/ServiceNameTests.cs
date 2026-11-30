using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Xunit;

namespace Lari.AI.Observability.OpenTelemetry.Tests;

[Collection(PipelineCollection.Name)]
public class ServiceNameTests
{
    private static IHost Build(string? serviceName)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ApplicationName = "Lari.Tests" });
        builder.AddLariOpenTelemetry(new LariOpenTelemetryOptions
        {
            ExportersEnabled = false,
            MetricsMode = LariMetricsMode.Scrape,
            ServiceName = serviceName,
        });
        return builder.Build();
    }

    private static string? NameOf(global::OpenTelemetry.Resources.Resource resource) =>
        resource.Attributes.FirstOrDefault(a => a.Key == "service.name").Value as string;

    [Theory]
    [InlineData("lari-api", "lari-api")]
    [InlineData(null, "Lari.Tests")]
    [InlineData("  ", "Lari.Tests")]
    public void TracesAndMetrics_UseTheOverrideOrTheApplicationName(string? configured, string expected)
    {
        using var host = Build(configured);

        Assert.Equal(expected, NameOf(host.Services.GetRequiredService<TracerProvider>().GetResource()));
        Assert.Equal(expected, NameOf(host.Services.GetRequiredService<MeterProvider>().GetResource()));
    }
}

public class PerSignalEndpointPlanTests
{
    private static readonly Uri Shared = new("http://alloy:4317");
    private static readonly Uri Tempo = new("http://tempo:4317");

    [Fact]
    public void SignalEndpoints_FallBackToTheSharedEndpoint()
    {
        var plan = LariOpenTelemetryPlan.Create(new LariOpenTelemetryOptions { OtlpEndpoint = Shared, TracesEndpoint = Tempo });

        Assert.Equal(Tempo, plan.EndpointFor(OtlpSignal.Traces));
        Assert.Equal(Shared, plan.EndpointFor(OtlpSignal.Metrics));
    }

    [Fact]
    public void ApplyTo_UsesTheSignalEndpointAndItsHttpPath()
    {
        var plan = LariOpenTelemetryPlan.Create(new LariOpenTelemetryOptions
        {
            Protocol = LariOtlpProtocol.HttpProtobuf,
            OtlpEndpoint = new Uri("http://alloy:4318"),
            TracesEndpoint = new Uri("http://tempo:4318"),
        });
        var traces = new global::OpenTelemetry.Exporter.OtlpExporterOptions();
        var metrics = new global::OpenTelemetry.Exporter.OtlpExporterOptions();

        plan.ApplyTo(traces, OtlpSignal.Traces);
        plan.ApplyTo(metrics, OtlpSignal.Metrics);

        Assert.Equal("http://tempo:4318/v1/traces", traces.Endpoint.ToString());
        Assert.Equal("http://alloy:4318/v1/metrics", metrics.Endpoint.ToString());
    }

    [Fact]
    public void ExporterFlags_CanBeSetPerSignalAndStillHonorTheSingleMetricsPath()
    {
        var onlyTraces = LariOpenTelemetryPlan.Create(new LariOpenTelemetryOptions
        {
            MetricsMode = LariMetricsMode.Otlp,
            ExportersEnabled = true,
            MetricsExporterEnabled = false,
        });
        var onlyMetrics = LariOpenTelemetryPlan.Create(new LariOpenTelemetryOptions
        {
            MetricsMode = LariMetricsMode.Otlp,
            ExportersEnabled = false,
            MetricsExporterEnabled = true,
        });
        var scrape = LariOpenTelemetryPlan.Create(new LariOpenTelemetryOptions
        {
            MetricsMode = LariMetricsMode.Scrape,
            MetricsExporterEnabled = true,
        });

        Assert.True(onlyTraces.TracesExporter);
        Assert.False(onlyTraces.MetricsExporter);
        Assert.False(onlyMetrics.TracesExporter);
        Assert.True(onlyMetrics.MetricsExporter);
        Assert.False(scrape.MetricsExporter);
    }

    [Fact]
    public void Validation_RejectsNonHttpSignalEndpoints()
    {
        Assert.Throws<InvalidOperationException>(() => new LariOpenTelemetryOptions { TracesEndpoint = new Uri("ftp://x") }.Validate());
        Assert.Throws<InvalidOperationException>(() => new LariOpenTelemetryOptions { MetricsEndpoint = new Uri("ftp://x") }.Validate());
    }
}
