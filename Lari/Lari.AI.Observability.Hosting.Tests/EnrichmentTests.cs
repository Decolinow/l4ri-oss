using System.Security.Claims;
using Lari.AI.Observability.Logging.Context;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace Lari.AI.Observability.Hosting.Tests;

[Collection(GlobalLoggerCollection.Name)]
public sealed class EnrichmentTests : IDisposable
{
    private sealed class CapturingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed class FixedProvider(string tenant) : ILogContextProvider
    {
        public string? GetTenantId() => tenant;
    }

    public void Dispose()
    {
        new HttpContextAccessor().HttpContext = null;
        Log.CloseAndFlush();
    }

    private static (WebApplicationBuilder Builder, CapturingSink Sink) Configure(
        ILogContextProvider? provider = null,
        params (string Key, string? Value)[] entries)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = "Lari.Tests" });
        builder.Configuration.AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)));
        var sink = new CapturingSink();
        LariObservabilityExtensions.ConfigureLariObservability(
            builder,
            sinks => sinks.WriteTo.Sink(sink),
            null,
            null,
            static (_, _, _, _) => { },
            provider);
        return (builder, sink);
    }

    [Fact]
    public void EventsCarryServiceVersionAndEnvironment()
    {
        var (_, sink) = Configure(entries: [("Lari:Observability:Environment", "staging"), ("Lari:Observability:ServiceVersion", "9.8.7")]);

        Log.Information("hello");

        var logged = Assert.Single(sink.Events);
        Assert.Equal("\"staging\"", logged.Properties["deployment.environment"].ToString());
        Assert.Equal("\"9.8.7\"", logged.Properties["service.version"].ToString());
    }

    [Fact]
    public void EnvironmentDefaultsToTheHostEnvironmentName()
    {
        var (builder, sink) = Configure();

        Log.Information("hello");

        Assert.Equal(
            "\"" + builder.Environment.EnvironmentName + "\"",
            Assert.Single(sink.Events).Properties["deployment.environment"].ToString());
    }

    [Fact]
    public void TenantComesFromTheRequestClaimByDefault()
    {
        var (_, sink) = Configure();
        _ = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("lari:tenant_id", "tenant-z")], "test")),
            },
        };

        Log.Information("inside a request");

        Assert.Equal("\"tenant-z\"", Assert.Single(sink.Events).Properties["tenant_id"].ToString());
    }

    [Fact]
    public void OutsideARequestThereIsNoTenantProperty()
    {
        var (_, sink) = Configure();

        Log.Information("background work");

        Assert.False(Assert.Single(sink.Events).Properties.ContainsKey("tenant_id"));
    }

    [Fact]
    public void ACustomProviderReplacesTheClaimLookup()
    {
        var (_, sink) = Configure(new FixedProvider("from-provider"));

        Log.Information("hello");

        Assert.Equal("\"from-provider\"", Assert.Single(sink.Events).Properties["tenant_id"].ToString());
    }

    [Fact]
    public void WithTheMasterSwitchOff_NoEnrichmentIsAdded()
    {
        var (_, sink) = Configure(new FixedProvider("from-provider"), ("Lari:Observability:Enabled", "false"));

        Log.Information("hello");

        var properties = Assert.Single(sink.Events).Properties;
        Assert.False(properties.ContainsKey("tenant_id"));
        Assert.False(properties.ContainsKey("service.version"));
        Assert.False(properties.ContainsKey("deployment.environment"));
    }

    [Fact]
    public void TheCorrelationMiddlewareIsRegisteredAsAStartupFilter()
    {
        var (builder, _) = Configure();

        using var app = builder.Build();

        Assert.Contains(app.Services.GetServices<IStartupFilter>(), f => f.GetType().Name == "CorrelationIdStartupFilter");
    }

    [Fact]
    public void ResourceAttributes_AreTheSameSetForEverySignal()
    {
        var options = LariObservabilityOptions.FromConfiguration(
            LariObservabilityOptionsTests.Config(("Lari:Observability:ServiceVersion", "1.0.0")),
            "Production",
            "Lari.AI.Api");

        var attributes = options.ResourceAttributes();

        Assert.Equal("Lari.AI.Api", attributes["service.name"]);
        Assert.Equal("1.0.0", attributes["service.version"]);
        Assert.Equal("Production", attributes["deployment.environment"]);
    }

    [Fact]
    public void ResourceAttributes_OmitEmptyValues()
    {
        var options = LariObservabilityOptions.FromConfiguration(LariObservabilityOptionsTests.Config());

        Assert.Empty(options.ResourceAttributes());
    }

    [Fact]
    public void DefaultApplier_StartsTheOtlpSinkOnPathAWithoutBlockingTheCaller()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = "Lari.Tests" });
        builder.Configuration.AddInMemoryCollection(
        [
            new KeyValuePair<string, string?>("Lari:Observability:Otlp:Endpoint", "http://127.0.0.1:1"),
            new KeyValuePair<string, string?>("Lari:Observability:Otlp:Protocol", "http/protobuf"),
        ]);
        var sink = new CapturingSink();

        builder.ConfigureLariObservability(sinks => sinks.WriteTo.Sink(sink));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 200; i++) Log.Information("event {Index}", i);
        watch.Stop();

        Assert.Equal(200, sink.Events.Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
        Log.CloseAndFlush();
    }
}
