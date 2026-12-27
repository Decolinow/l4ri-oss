using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Hosting.Status.Tests;

/// <summary>The store health checks are registered one by one, with the names and tags the probes and the status screen rely on.</summary>
public sealed class ReadinessHealthChecksExtensionsTests
{
    private static HealthCheckRegistration Registered(IServiceCollection services, string name)
    {
        using var provider = services.BuildServiceProvider();
        return Assert.Single(
            provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations,
            registration => registration.Name == name);
    }

    [Fact]
    public void Mongo_IsReadyAndStatus()
    {
        var registration = Registered(new ServiceCollection().AddLariMongoReadinessHealthCheck(), "mongodb");

        Assert.Equal(["ready", "status"], registration.Tags.Order());
    }

    [Fact]
    public void Postgres_IsReadyAndStatus()
    {
        var registration = Registered(new ServiceCollection().AddLariPostgresReadinessHealthCheck(), "postgresql");

        Assert.Equal(["ready", "status"], registration.Tags.Order());
    }

    [Theory]
    [InlineData("Modules:qdrant:Host", "qdrant")]
    [InlineData("ConnectionStrings:Qdrant", "http://qdrant:6334")]
    public void TheStatusScreenProbesAQdrantConfiguredEitherWay(string key, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new(key, value)]).Build();

        var registration = Registered(new ServiceCollection().AddLariStatusHealthChecks(configuration), "qdrant");

        Assert.Contains("status", registration.Tags);
    }

    [Fact]
    public void RedisMemory_IsTaggedRedisOnly_SoItNeverMakesAPodUnready()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new("Lari:Redis:Memory:WarnPercent", "70")])
            .Build();
        var services = new ServiceCollection().AddLariRedisMemoryHealthCheck(configuration);

        var registration = Registered(services, "redis-memory");

        Assert.Equal(["redis"], registration.Tags);
        using var provider = services.BuildServiceProvider();
        Assert.Equal(70, provider.GetRequiredService<IOptions<Lari.AI.Distribution.Redis.Monitoring.RedisMemoryHealthOptions>>().Value.WarnPercent);
    }

    [Fact]
    public void RedisMemory_WorksWithoutAConfiguration()
    {
        var registration = Registered(new ServiceCollection().AddLariRedisMemoryHealthCheck(), "redis-memory");

        Assert.Contains("redis", registration.Tags);
    }
}
