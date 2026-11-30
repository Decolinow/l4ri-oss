using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Observability.Hosting.Tests;

/// <summary>The scrape endpoint settings, the Prometheus registration and the mapping of the endpoint.</summary>
public sealed class ApiScrapeEndpointTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private static IConfiguration Enabled(params (string Key, string Value)[] more)
        => Config([("Lari:Observability:Enabled", "true"), ("Lari:Observability:Metrics:Scrape:Enabled", "true"), .. more]);

    private sealed class FakeMapper : IScrapeEndpointMapper
    {
        public string? MappedPath { get; private set; }

        public IEndpointConventionBuilder Map(IEndpointRouteBuilder endpoints, string path)
        {
            MappedPath = path;
            return endpoints.MapGet(path, () => "metrics");
        }
    }

    [Fact]
    public void NothingConfigured_TheEndpointIsDisabled()
        => Assert.False(ApiScrapeEndpointOptions.FromConfiguration(Config()).Enabled);

    [Fact]
    public void TheEndpointNeedsBothSwitches()
    {
        Assert.False(ApiScrapeEndpointOptions.FromConfiguration(Config(("Lari:Observability:Metrics:Scrape:Enabled", "true"))).Enabled);
        Assert.False(ApiScrapeEndpointOptions.FromConfiguration(Config(("Lari:Observability:Enabled", "true"))).Enabled);
        Assert.True(ApiScrapeEndpointOptions.FromConfiguration(Enabled()).Enabled);
    }

    [Fact]
    public void TheDefaultsAreTheMetricsPathOnAnyPort()
    {
        var options = ApiScrapeEndpointOptions.FromConfiguration(Enabled());

        Assert.Equal(ApiScrapeEndpointOptions.DefaultPath, options.Path);
        Assert.Null(options.Port);
    }

    [Fact]
    public void ThePathAndThePortAreRead()
    {
        var options = ApiScrapeEndpointOptions.FromConfiguration(Enabled(
            ("Lari:Observability:Metrics:Scrape:Path", " /scrape "), ("Lari:Observability:Metrics:Scrape:Port", "9464")));

        Assert.Equal("/scrape", options.Path);
        Assert.Equal(9464, options.Port);
    }

    [Theory]
    [InlineData("metrics")]
    [InlineData("/a b")]
    [InlineData("/a?b")]
    [InlineData("/a#b")]
    public void AnInvalidPath_FailsNamingTheKey(string path)
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => ApiScrapeEndpointOptions.FromConfiguration(Enabled(("Lari:Observability:Metrics:Scrape:Path", path))));

        Assert.Contains("Lari:Observability:Metrics:Scrape:Path", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("70000")]
    [InlineData("x")]
    public void AnInvalidPort_FailsNamingTheKey(string port)
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => ApiScrapeEndpointOptions.FromConfiguration(Enabled(("Lari:Observability:Metrics:Scrape:Port", port))));

        Assert.Contains("Lari:Observability:Metrics:Scrape:Port", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADisabledEndpoint_RegistersNoExporterAndNoMapper()
    {
        var services = new ServiceCollection();

        services.AddLariApiPrometheusScrapeEndpoint(ApiScrapeEndpointOptions.Disabled);

        Assert.Empty(services);
    }

    [Fact]
    public void AnEnabledEndpoint_RegistersThePrometheusMapper()
    {
        var services = new ServiceCollection();

        services.AddLariApiPrometheusScrapeEndpoint(new ApiScrapeEndpointOptions(true, "/metrics", null));

        var mapper = Assert.Single(services, d => d.ServiceType == typeof(IScrapeEndpointMapper));
        Assert.Equal("PrometheusScrapeEndpointMapper", mapper.ImplementationType?.Name);
    }

    [Fact]
    public void ADisabledEndpoint_MapsNothingAndDeclaresNothing()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<IScrapeEndpointMapper, FakeMapper>();
        builder.Services.AddSingleton(new LariScrapeEndpointMarker());
        var app = builder.Build();

        app.MapLariApiScrapeEndpoint(ApiScrapeEndpointOptions.Disabled);

        Assert.False(app.Services.GetRequiredService<LariScrapeEndpointMarker>().IsMapped);
    }

    [Fact]
    public void AnEnabledEndpoint_IsMappedAtThePathAndDeclaredToTheDiagnostic()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.MarkLariScrapeEndpointMapped();
        var mapper = new FakeMapper();
        builder.Services.AddSingleton<IScrapeEndpointMapper>(mapper);
        var app = builder.Build();

        app.MapLariApiScrapeEndpoint(new ApiScrapeEndpointOptions(true, "/scrape", 9464));

        Assert.Equal("/scrape", mapper.MappedPath);
        Assert.True(app.Services.GetRequiredService<LariScrapeEndpointMarker>().IsMapped);
    }

    [Fact]
    public void AnEnabledEndpointWithoutAMapper_FailsNamingTheMapper()
    {
        var app = WebApplication.CreateBuilder().Build();

        var error = Assert.Throws<InvalidOperationException>(
            () => app.MapLariApiScrapeEndpoint(new ApiScrapeEndpointOptions(true, "/metrics", null)));

        Assert.Contains("IScrapeEndpointMapper", error.Message, StringComparison.Ordinal);
    }
}
