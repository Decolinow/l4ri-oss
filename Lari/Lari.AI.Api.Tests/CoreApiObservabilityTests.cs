using System.Net;
using Lari.AI.Observability.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Lari.AI.Runtime;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// Reference API observability: off by default, opt-in by configuration, with an opt-in scrape endpoint.
/// Most tests replace the exporter-specific mapping with a fake <see cref="IScrapeEndpointMapper"/> to cover the host
/// wiring; <see cref="RealPrometheusMapperServesPrometheusTextWithALariMeter"/> uses the real exporter.
/// The class runs alone (<see cref="ObservabilityProcessWideStateCollection"/>): its hosts replace the process-wide
/// Serilog <c>Log.Logger</c> and its tests install a console tee (<see cref="ConsoleTee"/>), and run in parallel with
/// the other classes' hosts that start left one test host waiting for its host for good.
/// </summary>
[Collection(ObservabilityProcessWideStateCollection.Name)]
public sealed class CoreApiObservabilityTests
{
    private const string FakeBody = "# TYPE lari_fake gauge\nlari_fake 1\n";
    private const string ScrapeWarning = "has not declared a metrics scrape endpoint";

    private static Dictionary<string, string?> Settings(
        bool enabled, bool? scrape = null, string? path = null, string? port = null, string? mode = null)
    {
        var settings = new Dictionary<string, string?> { ["Lari:Observability:Enabled"] = enabled ? "true" : "false" };
        if (scrape is not null) settings["Lari:Observability:Metrics:Scrape:Enabled"] = scrape.Value ? "true" : "false";
        if (path is not null) settings["Lari:Observability:Metrics:Scrape:Path"] = path;
        if (port is not null) settings["Lari:Observability:Metrics:Scrape:Port"] = port;
        if (mode is not null) settings["Lari:Observability:Metrics:Mode"] = mode;
        return settings;
    }

    private static CoreApiFactory Factory(
        Dictionary<string, string?>? settings, bool withMapper = true, bool logEmail = false, bool realMapper = false)
        => new()
        {
            Settings = settings ?? [],
            TestServiceConfiguration = services =>
            {
                if (!realMapper)
                {
                    services.RemoveAll<IScrapeEndpointMapper>();
                    if (withMapper)
                    {
                        services.AddSingleton<IScrapeEndpointMapper, FakeMapper>();
                    }
                }

                services.AddSingleton<IStartupFilter, LocalPortFilter>();
                if (logEmail)
                {
                    services.AddSingleton<IStartupFilter, EmailLoggingFilter>();
                }
            }
        };

    private static async Task<HttpStatusCode> GetStatusAsync(HttpClient client, string path, int? localPort = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (localPort is not null) request.Headers.Add(LocalPortFilter.Header, localPort.Value.ToString());
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        return response.StatusCode;
    }

    [Fact]
    public async Task DefaultConfigurationServesNoMetricsAndKeepsTheHostWorking()
    {
        await using var factory = Factory(null);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var client = tenant.Client;

        Assert.Equal(HttpStatusCode.NotFound, await GetStatusAsync(client, "/metrics"));
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(client, "/api/lari/status"));
    }

    [Fact]
    public async Task EnabledWithScrapeServesTheEndpointAnonymously()
    {
        await using var factory = Factory(Settings(enabled: true, scrape: true));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/metrics", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(FakeBody, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ScrapeKeysAreIgnoredWhileObservabilityIsDisabled()
    {
        await using var factory = Factory(Settings(enabled: false, scrape: true));
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var client = tenant.Client;

        Assert.Equal(HttpStatusCode.NotFound, await GetStatusAsync(client, "/metrics"));
    }

    [Fact]
    public async Task EnabledWithoutScrapeServesNoEndpoint()
    {
        await using var factory = Factory(Settings(enabled: true, scrape: false));
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var client = tenant.Client;

        Assert.Equal(HttpStatusCode.NotFound, await GetStatusAsync(client, "/metrics"));
    }

    [Fact]
    public async Task CustomPathMovesTheEndpoint()
    {
        await using var factory = Factory(Settings(enabled: true, scrape: true, path: "/internal/metrics"));
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var client = tenant.Client;

        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(client, "/internal/metrics"));
        Assert.Equal(HttpStatusCode.NotFound, await GetStatusAsync(client, "/metrics"));
    }

    [Fact]
    public async Task ConfiguredPortAnswers404OnAnyOtherLocalPort()
    {
        await using var factory = Factory(Settings(enabled: true, scrape: true, port: "9464"));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, await GetStatusAsync(client, "/metrics", localPort: 8080));
        Assert.Equal(HttpStatusCode.NotFound, await GetStatusAsync(client, "/metrics"));
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(client, "/metrics", localPort: 9464));
    }

    [Fact]
    public async Task RealPrometheusMapperServesPrometheusTextWithALariMeter()
    {
        await using var factory = Factory(Settings(enabled: true, scrape: true), realMapper: true);
        using var client = factory.CreateClient();
        LariDiagnostics.AgentRunsCounter.Add(1);

        using var response = await client.GetAsync("/metrics", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("# TYPE lari_agent_runs", body);
        Assert.Contains("lari_agent_runs_total", body);
    }

    [Fact]
    public async Task RedisGaugesAreScrapedUnderTheNamesOfTheAlertRules()
    {
        // The chart's alert rules (lari_redis_memory_used_ratio, lari_redis_up, lari_redis_feed_lag) assume these Prometheus names.
        var settings = Settings(enabled: true, scrape: true);
        settings["ConnectionStrings:Redis"] = "redis.invalid:6379,abortConnect=false,connectTimeout=500,syncTimeout=500";
        await using var factory = Factory(settings, realMapper: true);
        using var client = factory.CreateClient();
        string body;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                using var response = await client.GetAsync("/metrics", timeout.Token);
                body = await response.Content.ReadAsStringAsync(timeout.Token);
                if (body.Contains("lari_redis_up", StringComparison.Ordinal))
                {
                    break;
                }

                await Task.Delay(200, timeout.Token);
            }
        }

        Assert.Contains("lari_redis_up", body);
        Assert.Contains("lari_redis_memory_used_ratio", body);
        Assert.Contains("lari_redis_memory_used_bytes", body);
        Assert.Contains("lari_redis_memory_max_bytes", body);
        Assert.Contains("lari_redis_feed_lag", body);
        Assert.Contains("lari_redis_feed_pending", body);
    }

    [Fact]
    public async Task DefaultHostRegistersNoPrometheusMapper()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();

        Assert.Null(factory.Services.GetService<IScrapeEndpointMapper>());
    }

    [Fact]
    public async Task EnablingScrapeWithoutAMapperRefusesStartupWithAClearMessage()
    {
        await using var factory = Factory(Settings(enabled: true, scrape: true), withMapper: false);

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("IScrapeEndpointMapper", Flatten(error));
    }

    [Theory]
    [InlineData("path", "metrics", null)]
    [InlineData("path", "/bad path", null)]
    [InlineData("port", null, "0")]
    [InlineData("port", null, "70000")]
    [InlineData("port", null, "http")]
    public void InvalidScrapeSettingsAreRejected(string key, string? path, string? port)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(Settings(enabled: true, scrape: true, path: path, port: port))
            .Build();

        var error = Assert.Throws<InvalidOperationException>(() => ApiScrapeEndpointOptions.FromConfiguration(configuration));

        Assert.Contains("Lari:Observability:Metrics:Scrape:" + (key == "path" ? "Path" : "Port"), error.Message);
    }

    [Fact]
    public void ScrapeOptionsDefaultToDisabledWithTheStandardPath()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(Settings(enabled: true, scrape: true)).Build();
        var options = ApiScrapeEndpointOptions.FromConfiguration(configuration);

        Assert.True(options.Enabled);
        Assert.Equal("/metrics", options.Path);
        Assert.Null(options.Port);
        Assert.False(ApiScrapeEndpointOptions.FromConfiguration(new ConfigurationBuilder().Build()).Enabled);
    }

    [Fact]
    public async Task MissingScrapeEndpointWarningIsLoggedOnlyWhenEnabledWithoutAScrapeEndpoint()
    {
        var withoutScrape = await RunAndCaptureConsoleAsync(Settings(enabled: true, scrape: false));
        Assert.Equal(1, CountOccurrences(withoutScrape, ScrapeWarning));

        var withScrape = await RunAndCaptureConsoleAsync(Settings(enabled: true, scrape: true));
        Assert.DoesNotContain(ScrapeWarning, withScrape);

        var defaults = await RunAndCaptureConsoleAsync(Settings(enabled: false));
        Assert.DoesNotContain(ScrapeWarning, defaults);
    }

    [Fact]
    public async Task EnabledObservabilityRedactsEmailAddressesAndReturnsACorrelationId()
    {
        using var capture = ConsoleTee.Begin();
        await using (var factory = Factory(Settings(enabled: true, scrape: true), logEmail: true))
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync("/api/lari/status", TestContext.Current.CancellationToken);

            Assert.True(response.Headers.TryGetValues("X-Correlation-Id", out var ids));
            Assert.False(string.IsNullOrWhiteSpace(ids!.Single()));
        }

        var output = capture.Text;
        Assert.Contains("Request from", output);
        Assert.DoesNotContain("jane.doe@example.com", output);
    }

    [Fact]
    public async Task DisabledObservabilityLeavesTheCorrelationHeaderToTheHost()
    {
        await using var factory = Factory(Settings(enabled: false));
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/lari/status", TestContext.Current.CancellationToken);

        Assert.False(response.Headers.Contains("X-Correlation-Id"));
    }

    private static async Task<string> RunAndCaptureConsoleAsync(Dictionary<string, string?> settings)
    {
        // The capture holds what the host started here writes to the console (see ConsoleTee).
        using var capture = ConsoleTee.Begin();
        await using (var factory = Factory(settings))
        {
            using var client = factory.CreateClient();
            Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(client, "/api/lari/status"));
        }

        return capture.Text;
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string Flatten(Exception exception)
    {
        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            messages.Add(current.Message);
            if (current.InnerException is null) break;
        }

        return string.Join(" | ", messages);
    }

    private sealed class FakeMapper : IScrapeEndpointMapper
    {
        public IEndpointConventionBuilder Map(IEndpointRouteBuilder endpoints, string path)
            => endpoints.MapGet(path, () => Results.Text(FakeBody, "text/plain"));
    }

    /// <summary>Lets a test choose the local port a request "arrived" on; the in-memory server has none.</summary>
    private sealed class LocalPortFilter : IStartupFilter
    {
        public const string Header = "X-Test-Local-Port";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (int.TryParse(context.Request.Headers[Header], out var port))
                {
                    context.Connection.LocalPort = port;
                }

                await nextMiddleware();
            });
            next(app);
        };
    }

    private sealed class EmailLoggingFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("ObservabilityTest")
                    .LogInformation("Request from {Email}", "jane.doe@example.com");
                await nextMiddleware();
            });
            next(app);
        };
    }
}

/// <summary>
/// Collection of the tests that change process-wide state (<c>Log.Logger</c>, <c>Console.Out</c>). A collection that
/// disables parallelization runs by itself, with no test of another class in flight.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ObservabilityProcessWideStateCollection
{
    public const string Name = "ObservabilityProcessWideState";
}
