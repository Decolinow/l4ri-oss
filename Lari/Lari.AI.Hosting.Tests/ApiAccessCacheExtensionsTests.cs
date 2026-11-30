using Lari.AI.Core.Identity.Caching;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Caching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lari.AI.Hosting.Tests;

/// <summary>The public access cache registration: the mode follows <c>Lari:Access:Cache:Mode</c> and the Redis connection string.</summary>
public sealed class ApiAccessCacheExtensionsTests
{
    private static ServiceProvider Build(params (string Key, string Value)[] values)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariInMemoryCorePersistenceStores();
        services.AddLariApiAccessCache(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void WithoutRedis_AutoIsTheInProcessCacheWithItsStartWarning()
    {
        using var provider = Build();

        Assert.IsType<ProcessAccessCacheBackend>(provider.GetRequiredService<IAccessCacheBackend>());
        Assert.Contains(provider.GetServices<IHostedService>(), service => service.GetType().Name == "ProcessAccessCacheWarning");
    }

    [Fact]
    public void WithRedis_AutoIsTheRedisBackend_AndNoProcessWarning()
    {
        using var provider = Build(("ConnectionStrings:Redis", "redis.invalid:6379,abortConnect=false"));

        Assert.Equal("RedisAccessCacheBackend", provider.GetRequiredService<IAccessCacheBackend>().GetType().Name);
        Assert.DoesNotContain(provider.GetServices<IHostedService>(), service => service.GetType().Name == "ProcessAccessCacheWarning");
    }

    [Fact]
    public void ModeOff_RegistersNoBackend()
    {
        using var provider = Build(("Lari:Access:Cache:Mode", "off"));

        Assert.Null(provider.GetService<IAccessCacheBackend>());
    }

    [Fact]
    public void RedisMode_WithoutAConnectionString_FailsNamingBothKeys()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Build(("Lari:Access:Cache:Mode", "redis")));

        Assert.Contains("ConnectionStrings:Redis", error.Message, StringComparison.Ordinal);
        Assert.Contains("Lari:Access:Cache:Mode", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANullArgument_IsRefused()
    {
        Assert.Throws<ArgumentNullException>(() => ApiAccessCacheExtensions.AddLariApiAccessCache(null!, new ConfigurationBuilder().Build()));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddLariApiAccessCache(null!));
    }
}
