using System.Diagnostics;
using System.Net;
using DotNet.Testcontainers.Builders;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Xunit;

namespace Lari.AI.Observability.Contract.Tests;

/// <summary>Contract tests against a real Tempo and the Alloy validate command (Docker required).</summary>
[Trait("Category", ObsGate.ContractCategory)]
public class TempoAndAlloyContractTests
{
    [ContractFact]
    public async Task Tempo_AcceptsOtlpTracesAndServesThemById()
    {
        await using var tempo = await Containers.StartTempoAsync();
        var service = SinkFactory.NewServiceName();
        var source = new ActivitySource("Lari.AI.Contract");

        using (var provider = Sdk.CreateTracerProviderBuilder()
                   .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService(service, serviceVersion: "1.2.3"))
                   .AddSource(source.Name)
                   .AddOtlpExporter(o =>
                   {
                       o.Protocol = OtlpExportProtocol.HttpProtobuf;
                       o.Endpoint = new Uri(tempo.Base(4318), "/v1/traces");
                   })
                   .Build()!)
        {
            using var activity = source.StartActivity("contract-request");
            Assert.NotNull(activity);
            activity.SetTag("tenant_id", "tenant-a");
            var traceId = activity.TraceId.ToHexString();
            activity.Stop();
            Assert.True(provider.ForceFlush(10_000), "the exporter flushed");

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var deadline = DateTime.UtcNow.AddSeconds(60);
            string? body = null;
            while (DateTime.UtcNow < deadline)
            {
                using var response = await http.GetAsync(new Uri(tempo.Base(3200), "/api/traces/" + traceId));
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    body = await response.Content.ReadAsStringAsync();
                    break;
                }

                await Task.Delay(500);
            }

            Assert.NotNull(body);
            Assert.Contains("contract-request", body);
            Assert.Contains(service, body);
        }
    }

    private static async Task<(long? ExitCode, string Output)> ValidateAsync(string config)
    {
        var alloy = new ContainerBuilder(Images.Alloy)
            .WithEntrypoint("sleep")
            .WithCommand("infinity")
            .WithEnvironment("LOKI_OTLP_ENDPOINT", "http://loki:3100/otlp")
            .WithEnvironment("TEMPO_OTLP_ENDPOINT", "tempo:4317")
            .WithResourceMapping(Configs.Read(config), "/etc/alloy/config.alloy")
            .Build();
        await using (alloy)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await alloy.StartAsync(timeout.Token);
            var result = await alloy.ExecAsync(["/bin/alloy", "validate", "/etc/alloy/config.alloy"], timeout.Token);
            return (result.ExitCode, result.Stdout + result.Stderr);
        }
    }

    [ContractFact]
    public async Task Alloy_ValidateAcceptsTheReferencePipeline()
    {
        var (exitCode, output) = await ValidateAsync("alloy.alloy");

        Assert.True(exitCode is 0, "alloy validate failed: " + output);
    }

    [ContractFact]
    public async Task Alloy_ValidateRejectsABrokenPipeline()
    {
        var (exitCode, output) = await ValidateAsync("alloy-invalid.alloy");

        Assert.True(exitCode is not 0, "validate must fail");
        Assert.False(string.IsNullOrWhiteSpace(output), "validate explains the failure");
    }
}
