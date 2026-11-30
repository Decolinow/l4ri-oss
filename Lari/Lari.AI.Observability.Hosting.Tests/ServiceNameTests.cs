using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Serilog;
using Xunit;

namespace Lari.AI.Observability.Hosting.Tests;

[Collection(GlobalLoggerCollection.Name)]
public sealed class ServiceNameTests : IDisposable
{
    public void Dispose() => Log.CloseAndFlush();

    private static LariObservabilityOptions Read(string? hostName, params (string Key, string? Value)[] entries) =>
        LariObservabilityOptions.FromConfiguration(LariObservabilityOptionsTests.Config(entries), "Production", hostName);

    [Fact]
    public void Default_IsTheHostApplicationName()
    {
        Assert.Equal("Lari.Host", Read("Lari.Host").ServiceName);
    }

    [Fact]
    public void ConfigurationKey_OverridesTheHostApplicationName()
    {
        var options = Read("Lari.Host", ("Lari:Observability:ServiceName", " lari-api "));

        Assert.Equal("lari-api", options.ServiceName);
        Assert.Equal("lari-api", options.ResourceAttributes()["service.name"]);
    }

    [Fact]
    public void BlankConfigurationKey_KeepsTheHostApplicationName()
    {
        Assert.Equal("Lari.Host", Read("Lari.Host", ("Lari:Observability:ServiceName", "  ")).ServiceName);
    }

    private static WebApplicationBuilder Create(string? serviceName)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = "Lari.Tests" });
        if (serviceName is not null)
            builder.Configuration.AddInMemoryCollection([new("Lari:Observability:ServiceName", serviceName)]);
        builder.ConfigureLariObservability();
        return builder;
    }

    [Theory]
    [InlineData("lari-example", "lari-example")]
    [InlineData(null, "Lari.Tests")]
    public void TracesAndMetrics_CarryTheServiceName(string? configured, string expected)
    {
        using var app = Create(configured).Build();

        Assert.Equal(expected, ServiceNameOf(app.Services.GetRequiredService<TracerProvider>().GetResource()));
        Assert.Equal(expected, ServiceNameOf(app.Services.GetRequiredService<MeterProvider>().GetResource()));
    }

    private static string? ServiceNameOf(global::OpenTelemetry.Resources.Resource resource) =>
        resource.Attributes.FirstOrDefault(a => a.Key == "service.name").Value as string;
}
