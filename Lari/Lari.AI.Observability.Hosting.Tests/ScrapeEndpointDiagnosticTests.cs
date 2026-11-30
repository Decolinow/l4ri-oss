using Lari.AI.Observability.OpenTelemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Xunit;

namespace Lari.AI.Observability.Hosting.Tests;

[Collection(GlobalLoggerCollection.Name)]
public sealed class ScrapeEndpointDiagnosticTests : IDisposable
{
    public void Dispose() => Log.CloseAndFlush();

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static (ScrapeEndpointDiagnostic Diagnostic, ListLogger<ScrapeEndpointDiagnostic> Logger, LariScrapeEndpointMarker Marker) Create(
        Action<LariObservabilityOptions>? configure = null)
    {
        var options = new LariObservabilityOptions();
        configure?.Invoke(options);
        var marker = new LariScrapeEndpointMarker();
        var logger = new ListLogger<ScrapeEndpointDiagnostic>();
        return (new ScrapeEndpointDiagnostic(options, marker, logger), logger, marker);
    }

    [Fact]
    public async Task ScrapeMode_WithoutAnEndpoint_WarnsOnce()
    {
        var (diagnostic, logger, _) = Create();

        await diagnostic.StartAsync(TestContext.Current.CancellationToken);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("MarkLariScrapeEndpointMapped", entry.Message);
        Assert.Contains("Lari:Observability:Metrics:Mode", entry.Message);
    }

    [Fact]
    public async Task ScrapeMode_WithTheMarker_IsSilent()
    {
        var (diagnostic, logger, marker) = Create();
        marker.MarkMapped();

        await diagnostic.StartAsync(TestContext.Current.CancellationToken);

        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ScrapeMode_WithTheScrapeEndpointDeclaredInOptions_IsSilent()
    {
        var (diagnostic, logger, _) = Create(o => o.ScrapeEndpointEnabled = true);

        await diagnostic.StartAsync(TestContext.Current.CancellationToken);

        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task OtlpMode_AndDisabledObservability_AreSilent()
    {
        var (otlp, otlpLogger, _) = Create(o => o.MetricsMode = LariMetricsMode.Otlp);
        var (off, offLogger, _) = Create(o => o.Enabled = false);

        await otlp.StartAsync(TestContext.Current.CancellationToken);
        await off.StartAsync(TestContext.Current.CancellationToken);

        Assert.Empty(otlpLogger.Entries);
        Assert.Empty(offLogger.Entries);
    }

    [Fact]
    public async Task RequireScrapeEndpoint_FailsFastWithoutLogging()
    {
        var (diagnostic, logger, _) = Create(o => o.RequireScrapeEndpoint = true);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => diagnostic.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("RequireScrapeEndpoint", ex.Message);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task RequireScrapeEndpoint_PassesWhenMapped()
    {
        var (diagnostic, _, marker) = Create(o => o.RequireScrapeEndpoint = true);
        marker.MarkMapped();

        await diagnostic.StartAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void RequireScrapeEndpoint_IsReadFromConfiguration()
    {
        var options = LariObservabilityOptions.FromConfiguration(
            LariObservabilityOptionsTests.Config(("Lari:Observability:Metrics:RequireScrapeEndpoint", "true")));

        Assert.True(options.RequireScrapeEndpoint);
        Assert.False(LariObservabilityOptions.FromConfiguration(LariObservabilityOptionsTests.Config()).RequireScrapeEndpoint);
    }

    private static WebApplicationBuilder CreateBuilder(params (string Key, string? Value)[] entries)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = "Lari.Tests" });
        builder.Configuration.AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)));
        return builder;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MarkingThroughTheServiceCollection_WorksBeforeOrAfterConfigure(bool markFirst)
    {
        var builder = CreateBuilder();
        if (markFirst) builder.Services.MarkLariScrapeEndpointMapped();
        builder.ConfigureLariObservability();
        if (!markFirst) builder.Services.MarkLariScrapeEndpointMapped();

        using var app = builder.Build();

        Assert.True(app.Services.GetRequiredService<LariScrapeEndpointMarker>().IsMapped);
    }

    [Fact]
    public void MarkingThroughTheBuiltHost_IsVisibleToTheDiagnostic()
    {
        var builder = CreateBuilder();
        builder.ConfigureLariObservability();
        using var app = builder.Build();

        Assert.False(app.Services.GetRequiredService<LariScrapeEndpointMarker>().IsMapped);
        ((IHost)app).MarkLariScrapeEndpointMapped();

        Assert.True(app.Services.GetRequiredService<LariScrapeEndpointMarker>().IsMapped);
    }

    [Fact]
    public void ConfigureLariObservability_RegistersTheDiagnosticOnce()
    {
        var builder = CreateBuilder();
        builder.ConfigureLariObservability();
        builder.ConfigureLariObservability();

        using var app = builder.Build();

        Assert.Single(app.Services.GetServices<IHostedService>().OfType<ScrapeEndpointDiagnostic>());
    }

    [Fact]
    public async Task RequireScrapeEndpoint_RefusesToStartAHostThatMapsNothing()
    {
        var builder = CreateBuilder(("Lari:Observability:Metrics:RequireScrapeEndpoint", "true"));
        builder.ConfigureLariObservability();
        using var app = builder.Build();

        await Assert.ThrowsAsync<InvalidOperationException>(() => app.Services.GetServices<IHostedService>()
            .OfType<ScrapeEndpointDiagnostic>().Single().StartAsync(TestContext.Current.CancellationToken));
    }
}
