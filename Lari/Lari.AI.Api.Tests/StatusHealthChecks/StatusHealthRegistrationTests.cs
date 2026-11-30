using Lari.AI.Api.DependencyInjection;
using Lari.AI.Hosting.Status;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Api.Tests.StatusHealthChecks;

public sealed class StatusHealthRegistrationTests
{
    private static IReadOnlyList<HealthCheckRegistration> Register(Dictionary<string, string?> settings, Action<IServiceCollection>? more = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariStatusHealthChecks(configuration);
        more?.Invoke(services);
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.ToList();
    }

    private static string[] Names(IEnumerable<HealthCheckRegistration> registrations) => registrations.Select(r => r.Name).Order().ToArray();

    [Fact]
    public void NoConnectionString_RegistersNoRedisCheck_AndNothingElseThatIsNotConfigured()
    {
        var registrations = Register([]);

        // Object storage is always there (the default provider is storage-local); nothing else is configured.
        Assert.Equal(["storage"], Names(registrations));
    }

    [Fact]
    public void EachConfiguredDependencyRegistersItsCheck()
    {
        var registrations = Register(new()
        {
            ["ConnectionStrings:Redis"] = "redis:6379",
            ["Modules:qdrant:Host"] = "qdrant",
            ["Modules:neo4j:Uri"] = "bolt://neo4j:7687",
            ["Logging:Loki:Url"] = "http://loki:3100",
            ["System:Status:Probes:PrometheusUrl"] = "http://prometheus:9090",
        });

        Assert.Equal(["loki", "neo4j", "prometheus", "qdrant", "redis", "storage"], Names(registrations));
    }

    [Fact]
    public void LokiNeedsAnUrlAndIsOffWhenDisabled()
    {
        Assert.DoesNotContain("loki", Names(Register(new() { ["Logging:Loki:Enabled"] = "true" })));
        Assert.DoesNotContain("loki", Names(Register(new() { ["Logging:Loki:Url"] = "http://loki:3100", ["Logging:Loki:Enabled"] = "false" })));
        Assert.DoesNotContain("prometheus", Names(Register(new() { ["System:Status:Probes:PrometheusUrl"] = "not a url" })));
    }

    [Fact]
    public void EveryStatusCheckCarriesTheStatusTagAndNoReadyTag_ExceptMongoAndPostgres()
    {
        var registrations = Register(new()
        {
            ["ConnectionStrings:Redis"] = "redis:6379",
            ["Modules:qdrant:Host"] = "qdrant",
            ["Modules:neo4j:Uri"] = "bolt://neo4j:7687",
            ["Logging:Loki:Url"] = "http://loki:3100",
            ["System:Status:Probes:PrometheusUrl"] = "http://prometheus:9090",
        });

        Assert.All(registrations, registration =>
        {
            Assert.Equal(["status"], registration.Tags.ToArray());
            Assert.Equal(TimeSpan.FromSeconds(3), registration.Timeout);
            Assert.Equal(HealthStatus.Unhealthy, registration.FailureStatus);
        });

        // The two persistence checks are the exception: they are ready and status.
        var persistence = new ServiceCollection();
        persistence.AddLogging();
        persistence.AddLariApiCorePersistenceStores(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Mongo"] = "mongodb://lari:pw@mongo.invalid/?authSource=admin&serverSelectionTimeoutMS=500",
        }).Build());
        using var provider = persistence.BuildServiceProvider();
        var mongo = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Single(r => r.Name == "mongodb");
        Assert.Equal(["ready", "status"], mongo.Tags.Order().ToArray());
    }

    [Fact]
    public void TheProbeTimeoutIsConfigurable()
    {
        var registrations = Register(new() { ["System:Status:ProbeTimeoutSeconds"] = "7" });

        Assert.Equal(TimeSpan.FromSeconds(7), registrations.Single().Timeout);
    }

    [Fact]
    public async Task ReadyChecksAreUnchanged_InTheHostWithoutExternalInfrastructure()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();
        var registrations = factory.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;

        Assert.Equal(["self"], Names(registrations.Where(r => r.Tags.Contains("ready"))));
        // The only status-only check of a bare host is the object storage probe.
        Assert.Equal(["storage"], Names(registrations.Where(r => r.Tags.Contains("status") && !r.Tags.Contains("ready"))));
        var readiness = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.OK, readiness.StatusCode);
    }
}
