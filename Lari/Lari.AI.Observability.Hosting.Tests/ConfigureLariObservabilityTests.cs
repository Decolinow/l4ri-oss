using Lari.AI.Observability.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace Lari.AI.Observability.Hosting.Tests;

// ConfigureLariObservability replaces the process-wide Serilog logger, so these tests must not run in parallel.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GlobalLoggerCollection
{
    public const string Name = "global-serilog-logger";
}

[Collection(GlobalLoggerCollection.Name)]
public sealed class ConfigureLariObservabilityTests : IDisposable
{
    private sealed class CapturingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed record Applied(LogPath Path, LariObservabilityOptions Options);

    public void Dispose() => Log.CloseAndFlush();

    private static WebApplicationBuilder CreateBuilder(params (string Key, string? Value)[] entries)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = "Lari.Tests" });
        builder.Configuration.AddInMemoryCollection(
            entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)));
        return builder;
    }

    private static (List<Applied> Calls, CapturingSink Sink) Configure(WebApplicationBuilder builder)
    {
        var calls = new List<Applied>();
        var sink = new CapturingSink();
        LariObservabilityExtensions.ConfigureLariObservability(
            builder,
            sinks => sinks.WriteTo.Sink(sink),
            null,
            null,
            (_, path, _, options) => calls.Add(new Applied(path, options)));
        return (calls, sink);
    }

    [Fact]
    public void OtlpOnly_StartsPathAAndNotPathB()
    {
        var (calls, sink) = Configure(CreateBuilder(("Lari:Observability:Otlp:Endpoint", "http://alloy:4317")));

        Assert.Equal(LogPath.Otlp, Assert.Single(calls).Path);
        Assert.Empty(sink.Events);
    }

    [Fact]
    public void LokiOnly_StartsPathBAndNotPathA()
    {
        var (calls, _) = Configure(CreateBuilder(("Logging:Loki:Url", "http://loki:3100")));

        Assert.Equal(LogPath.Loki, Assert.Single(calls).Path);
    }

    [Fact]
    public void Neither_AppliesNoRemotePathAndLogsToConsoleOnly()
    {
        var builder = CreateBuilder();
        var (calls, sink) = Configure(builder);

        Log.Information("hello");

        Assert.Empty(calls);
        Assert.Equal("hello", Assert.Single(sink.Events).RenderMessage());
        using var app = builder.Build();
        Assert.NotNull(app.Services.GetRequiredService<LariObservabilityOptions>());
    }

    [Fact]
    public void Both_AppliesPathAOnlyAndLogsExactlyOneWarning()
    {
        var (calls, sink) = Configure(CreateBuilder(
            ("Lari:Observability:Otlp:Endpoint", "http://alloy:4317"),
            ("Logging:Loki:Url", "http://loki:3100")));

        Assert.Equal(LogPath.Otlp, Assert.Single(calls).Path);
        var warning = Assert.Single(sink.Events);
        Assert.Equal(LogEventLevel.Warning, warning.Level);
        Assert.Contains("Loki", warning.RenderMessage());
    }

    [Fact]
    public void MasterSwitchOff_KeepsConsoleOnly()
    {
        var (calls, sink) = Configure(CreateBuilder(
            ("Lari:Observability:Enabled", "false"),
            ("Lari:Observability:Otlp:Endpoint", "http://alloy:4317")));

        Log.Information("still logs");

        Assert.Empty(calls);
        Assert.Equal("still logs", Assert.Single(sink.Events).RenderMessage());
    }

    [Fact]
    public void RegistersOptionsAndSelectionInServices()
    {
        var builder = CreateBuilder(("Logging:Loki:Url", "http://loki:3100"));
        Configure(builder);

        using var app = builder.Build();

        Assert.Equal(LogPath.Loki, app.Services.GetRequiredService<LogPathSelection>().Path);
        Assert.True(app.Services.GetRequiredService<LariObservabilityOptions>().LokiConfigured);
    }

    [Fact]
    public void WithOtlpEndpoint_RegistersOpenTelemetryProviders()
    {
        var builder = CreateBuilder(("Lari:Observability:Otlp:Endpoint", "http://alloy:4317"));
        Configure(builder);

        using var app = builder.Build();

        Assert.NotNull(app.Services.GetService<TracerProvider>());
    }

    [Fact]
    public void WithOtlpEndpoint_RegistersTheRedactionMeter()
    {
        Assert.Contains("Lari.AI.Observability.Logging", LariObservabilityExtensions.WithRedactionMeter(null));
        var merged = LariObservabilityExtensions.WithRedactionMeter(["custom", "Lari.AI.Observability.Logging"]);
        Assert.Equal(3, merged.Count);
        Assert.Contains("custom", merged);
        Assert.Contains("Lari.AI.Observability.Loki", merged);

        var builder = CreateBuilder(("Lari:Observability:Otlp:Endpoint", "http://alloy:4317"));
        Configure(builder);
        using var app = builder.Build();

        Assert.NotNull(app.Services.GetService<global::OpenTelemetry.Metrics.MeterProvider>());
    }

    [Fact]
    public void MasterSwitchOff_DoesNotRegisterTheMeterProvider()
    {
        var builder = CreateBuilder(("Lari:Observability:Enabled", "false"));
        Configure(builder);
        using var app = builder.Build();

        Assert.Null(app.Services.GetService<global::OpenTelemetry.Metrics.MeterProvider>());
    }

    [Fact]
    public void InvalidOptions_FailFastBeforeTouchingTheLogger()
    {
        var builder = CreateBuilder(("Lari:Observability:Traces:SamplingRatio", "7"));

        var ex = Assert.Throws<InvalidOperationException>(() => Configure(builder));

        Assert.Contains("Lari:Observability:Traces:SamplingRatio", ex.Message);
    }

[Fact]    public void DefaultApplier_StartsTheLokiSinkOnPathBWithoutBlockingTheCaller()    {        var builder = CreateBuilder(("Logging:Loki:Url", "http://127.0.0.1:1"));        var sink = new CapturingSink();        builder.ConfigureLariObservability(sinks => sinks.WriteTo.Sink(sink));        var watch = System.Diagnostics.Stopwatch.StartNew();        for (var i = 0; i < 200; i++) Log.Information("event {Index}", i);        watch.Stop();        Assert.Equal(200, sink.Events.Count);        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));        Log.CloseAndFlush();    }
    [Fact]
    public void RedactionStillAppliesWithTheSelectedPath()
    {
        var (_, sink) = Configure(CreateBuilder(("Logging:Loki:Url", "http://loki:3100")));

        Log.Information("Mail to {Address}", "maria@example.com");

        Assert.DoesNotContain("maria@example.com", Assert.Single(sink.Events).RenderMessage());
    }

    [Fact]
    public void ExistingTwoCallComposition_StillWorksUnchanged()
    {
        var builder = CreateBuilder();
        var sink = new CapturingSink();

        builder.ConfigureLariLogging(sinks => sinks.WriteTo.Sink(sink));
        global::Lari.AI.Observability.OpenTelemetry.LariOpenTelemetryExtensions.AddLariOpenTelemetry(builder);
        Log.Information("legacy {Value}", 1);

        Assert.Equal("legacy 1", Assert.Single(sink.Events).RenderMessage());
        using var app = builder.Build();
        Assert.NotNull(app.Services.GetService<TracerProvider>());
    }
}
