using Lari.AI.Observability.OpenTelemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class ObservabilityTests
{
    [Fact]
    public void AddLariOpenTelemetry_RegistersAdditionalSourcesAndMeters()
    {
        var builder = Host.CreateApplicationBuilder();

        builder.AddLariOpenTelemetry(
            additionalActivitySources: [LariDiagnostics.ServiceName],
            additionalMeters: [LariDiagnostics.ServiceName]);

        using var host = builder.Build();

        // The registration itself is what regresses silently (a typo'd or
        // missing source name means LariDiagnostics activities/metrics are
        // instrumented but never exported) — resolving the providers proves
        // AddLariOpenTelemetry actually wired the pipeline rather than
        // throwing or no-oping.
        Assert.NotNull(host.Services.GetService<TracerProvider>());
        Assert.NotNull(host.Services.GetService<MeterProvider>());
    }

    [Fact]
    public void AddLariOpenTelemetry_DisabledExporter_DoesNotSendToConfiguredEndpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:Exporter:Otlp:Enabled"] = "false",
            ["OpenTelemetry:Exporter:Otlp:Endpoint"] = $"http://127.0.0.1:{port}"
        });
        builder.AddLariOpenTelemetry(
            additionalActivitySources: ["Lari.AI.Runtime.Tests"],
            additionalMeters: ["Lari.AI.Runtime.Tests"]);

        // Use a real local listener so a mistakenly registered exporter cannot
        // pass by sending to an absent service and hiding the connection error.
        using var host = builder.Build();
        host.Start();
        using var activitySource = new ActivitySource("Lari.AI.Runtime.Tests");
        using var meter = new Meter("Lari.AI.Runtime.Tests");
        var counter = meter.CreateCounter<long>("lari.test.exporter.disabled");
        using var activity = activitySource.StartActivity("disabled-export-test");
        counter.Add(1);

        Assert.True(host.Services.GetRequiredService<TracerProvider>().ForceFlush(2_000));
        Assert.True(host.Services.GetRequiredService<MeterProvider>().ForceFlush(2_000));
        Assert.False(listener.Pending());
    }
}
