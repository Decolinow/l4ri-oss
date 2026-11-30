using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Xunit;

namespace Lari.AI.Observability.Hosting.Tests;

[Collection(GlobalLoggerCollection.Name)]
public sealed class PerSignalEndpointTests : IDisposable
{
    public void Dispose() => Log.CloseAndFlush();

    private static LariObservabilityOptions Read(params (string Key, string? Value)[] entries) =>
        LariObservabilityOptions.FromConfiguration(LariObservabilityOptionsTests.Config(entries), "Production");

    [Fact]
    public void WithoutSpecificKeys_EverySignalUsesTheSharedEndpoint()
    {
        var options = Read(("Lari:Observability:Otlp:Endpoint", "http://alloy:4317"));

        var shared = new Uri("http://alloy:4317");
        Assert.Equal(shared, options.EffectiveLogsEndpoint);
        Assert.Equal(shared, options.EffectiveTracesEndpoint);
        Assert.Equal(shared, options.EffectiveMetricsEndpoint);
        Assert.Null(options.OtlpLogsEndpoint);
    }

    [Fact]
    public void SpecificKeys_OverrideOnlyTheirSignal()
    {
        var options = Read(
            ("Lari:Observability:Otlp:Endpoint", "http://alloy:4317"),
            ("Lari:Observability:Otlp:Traces:Endpoint", "http://tempo:4317"),
            ("Lari:Observability:Otlp:Logs:Endpoint", "http://logs:4317"),
            ("Lari:Observability:Otlp:Metrics:Endpoint", "http://mimir:4317"));

        Assert.Equal(new Uri("http://logs:4317"), options.EffectiveLogsEndpoint);
        Assert.Equal(new Uri("http://tempo:4317"), options.EffectiveTracesEndpoint);
        Assert.Equal(new Uri("http://mimir:4317"), options.EffectiveMetricsEndpoint);
        Assert.Equal(new Uri("http://alloy:4317"), options.OtlpEndpoint);
    }

    [Fact]
    public void SpecificKeys_WorkWithoutAnySharedEndpoint()
    {
        var options = Read(("Lari:Observability:Otlp:Traces:Endpoint", "http://tempo:4317"));

        Assert.Null(options.OtlpEndpoint);
        Assert.Equal(new Uri("http://tempo:4317"), options.EffectiveTracesEndpoint);
        Assert.Null(options.EffectiveLogsEndpoint);
        Assert.False(options.OtlpConfigured);
    }

    [Fact]
    public void SharedEndpointTakesPrecedenceOverTheLegacyFallback()
    {
        var options = Read(
            ("Lari:Observability:Otlp:Endpoint", "http://collector:4317"),
            ("OpenTelemetry:Exporter:Otlp:Endpoint", "http://legacy:4317"));

        Assert.Equal(new Uri("http://collector:4317"), options.EffectiveLogsEndpoint);
        Assert.Equal(new Uri("http://collector:4317"), options.EffectiveTracesEndpoint);
    }

    [Theory]
    [InlineData("Logs")]
    [InlineData("Traces")]
    [InlineData("Metrics")]
    public void InvalidSpecificEndpoint_NamesTheKeyAndNotTheValue(string signal)
    {
        var key = "Lari:Observability:Otlp:" + signal + ":Endpoint";

        var ex = Assert.Throws<InvalidOperationException>(() => Read((key, "ftp://secret-host")));

        Assert.Contains(key, ex.Message);
        Assert.DoesNotContain("secret-host", ex.Message);
    }

    [Fact]
    public void LogsEnabledFalse_StillForcesTheLokiPathWithALogsEndpoint()
    {
        var options = Read(
            ("Lari:Observability:Otlp:Logs:Endpoint", "http://logs:4317"),
            ("Lari:Observability:Otlp:Logs:Enabled", "false"),
            ("Logging:Loki:Url", "http://loki:3100"));

        Assert.Equal(LogPath.Loki, LogPathSelection.Select(options).Path);
    }

    private static LogPath SelectedPath(params (string Key, string? Value)[] entries)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = "Lari.Tests" });
        builder.Configuration.AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)));
        LariObservabilityExtensions.ConfigureLariObservability(builder, null, null, null, (_, _, _, _) => { });
        using var app = builder.Build();
        return app.Services.GetRequiredService<LogPathSelection>().Path;
    }

    [Fact]
    public void TracesEndpointAlone_SendsNoLogsOverOtlp()
    {
        Assert.Equal(LogPath.None, SelectedPath(("Lari:Observability:Otlp:Traces:Endpoint", "http://tempo:4317")));
    }

    [Fact]
    public void TracesEndpointPlusLokiUrl_KeepsLogsOnLoki()
    {
        Assert.Equal(LogPath.Loki, SelectedPath(
            ("Lari:Observability:Otlp:Traces:Endpoint", "http://tempo:4317"),
            ("Logging:Loki:Url", "http://loki:3100")));
    }

    [Fact]
    public void LogsEndpointAlone_UsesOtlpLogs()
    {
        Assert.Equal(LogPath.Otlp, SelectedPath(("Lari:Observability:Otlp:Logs:Endpoint", "http://logs:4317")));
    }
}
