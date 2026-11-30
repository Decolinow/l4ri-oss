using Lari.AI.Extensions.Web;
using Lari.AI.Extensions.Web.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Hosting.Tests;

/// <summary>
/// <c>Lari:RateLimiting:Store</c>: <c>process</c> is the default and registers no limiter factory; <c>redis</c> needs
/// <c>ConnectionStrings:Redis</c> and registers the Redis one. The limiter behind a registered factory is driven through the host in
/// the API tests.
/// </summary>
public sealed class RateLimitStoreSelectionTests
{
    private const string Redis = "redis.invalid:6379,abortConnect=false";

    private static IConfiguration Config(params (string Key, string? Value)[] settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => s.Value)).Build();

    [Fact]
    public void StoreProcess_IsTheDefault_AndRegistersNoFactory()
    {
        var services = new ServiceCollection();

        services.AddLariApiRateLimitStore(Config(("ConnectionStrings:Redis", Redis)));

        Assert.Equal(LariRateLimitingOptions.ProcessStore, LariRateLimitingOptions.FromConfiguration(Config()).Store);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ILariRateLimiterFactory));
    }

    [Fact]
    public void StoreProcessWritten_RegistersNoFactory()
    {
        var services = new ServiceCollection();

        services.AddLariApiRateLimitStore(Config(("Lari:RateLimiting:Store", "process")));

        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ILariRateLimiterFactory));
    }

    [Fact]
    public void StoreRedis_RegistersTheRedisFactory()
    {
        var services = new ServiceCollection();
        services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(_ => throw new InvalidOperationException("Not resolved by registration."));

        services.AddLariApiRateLimitStore(Config(("Lari:RateLimiting:Store", "redis"), ("ConnectionStrings:Redis", Redis)));

        var descriptor = Assert.Single(services, d => d.ServiceType == typeof(ILariRateLimiterFactory));
        Assert.NotNull(descriptor.ImplementationFactory);
    }

    [Fact]
    public void StoreRedisWithoutConnectionString_FailsNamingBothKeys()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiRateLimitStore(Config(("Lari:RateLimiting:Store", "redis"))));

        Assert.Contains("Lari:RateLimiting:Store", error.Message, StringComparison.Ordinal);
        Assert.Contains("ConnectionStrings:Redis", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownStore_FailsListingTheAllowedValues()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiRateLimitStore(Config(("Lari:RateLimiting:Store", "memcached"))));

        Assert.Contains("Lari:RateLimiting:Store", error.Message, StringComparison.Ordinal);
        Assert.Contains("process, redis", error.Message, StringComparison.Ordinal);
    }
}
