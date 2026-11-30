using Lari.AI.Api.DependencyInjection;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Redis.Identity;
using Lari.AI.Runtime.Identity.Caching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>Which access cache a host gets from its configuration (the cache is part of the Redis integration; a host without Redis behaves as before).</summary>
public sealed class AccessCacheSelectionTests
{
    private static IConfiguration Configuration(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private static ServiceProvider Build(params (string Key, string Value)[] values)
    {
        var configuration = Configuration([.. values, ("LARI_ENCRYPTION_KEY", "a-test-secret-of-at-least-thirty-two-chars")]);
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging();
        services.AddLariAccessProfiles(); // the host registers it with the authentication, before the persistence provider
        services.AddLariApiCorePersistenceStores(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void WithoutRedisAutoSelectsTheInProcessCacheAndWarnsAtStart()
    {
        using var provider = Build();

        Assert.IsType<CachingEffectiveAccessResolver>(provider.GetRequiredService<IEffectiveAccessResolver>());
        Assert.IsType<ProcessAccessCacheBackend>(provider.GetRequiredService<IAccessCacheBackend>());
        Assert.IsType<InvalidatingUserAccessStore>(provider.GetRequiredService<IUserAccessStore>());
        var status = provider.GetRequiredService<AccessCacheCoordinator>().Status;
        Assert.Equal("process", status.Mode);
        Assert.NotNull(status.Note);
        Assert.Contains(provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), service => service.GetType().Name == "ProcessAccessCacheWarning");
    }

    [Fact]
    public void ModeOffWithoutRedisKeepsTheStores()
    {
        using var provider = Build(("Lari:Access:Cache:Mode", "off"));

        Assert.IsType<Lari.AI.Runtime.Identity.Authorization.StoreEffectiveAccessResolver>(provider.GetRequiredService<IEffectiveAccessResolver>());
        Assert.IsNotType<InvalidatingUserAccessStore>(provider.GetRequiredService<IUserAccessStore>());
        Assert.Null(provider.GetService<IAccessCacheBackend>());
    }

    [Fact]
    public void WithRedisTheCacheIsOnAndUsesTheRedisBackend()
    {
        using var provider = Build(("ConnectionStrings:Redis", "redis.invalid:6379,abortConnect=false"));

        Assert.IsType<CachingEffectiveAccessResolver>(provider.GetRequiredService<IEffectiveAccessResolver>());
        Assert.IsType<CachingAccessInvalidator>(provider.GetRequiredService<IAccessInvalidator>());
        Assert.IsType<RedisAccessCacheBackend>(provider.GetRequiredService<IAccessCacheBackend>());
        Assert.IsType<InvalidatingAccessProfileStore>(provider.GetRequiredService<IAccessProfileStore>());
        Assert.IsType<InvalidatingTenantMembershipStore>(provider.GetRequiredService<ITenantMembershipStore>());
        Assert.Contains(provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), service => service is RedisAccessInvalidationSubscriber);
    }

    [Fact]
    public void OffKeepsTheStoresEvenWithRedis()
    {
        using var provider = Build(("ConnectionStrings:Redis", "redis.invalid:6379,abortConnect=false"), ("Lari:Access:Cache:Mode", "off"));

        Assert.IsNotType<CachingEffectiveAccessResolver>(provider.GetRequiredService<IEffectiveAccessResolver>());
        Assert.IsNotType<InvalidatingUserAccessStore>(provider.GetRequiredService<IUserAccessStore>());
    }

    [Fact]
    public void ProcessModeNeedsNoRedis()
    {
        using var provider = Build(("Lari:Access:Cache:Mode", "process"));

        Assert.IsType<CachingEffectiveAccessResolver>(provider.GetRequiredService<IEffectiveAccessResolver>());
        Assert.IsType<ProcessAccessCacheBackend>(provider.GetRequiredService<IAccessCacheBackend>());
    }

    [Fact]
    public void RedisModeWithoutAConnectionStringStopsTheStartNamingBothKeys()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => Build(("Lari:Access:Cache:Mode", "redis")));

        Assert.Contains("ConnectionStrings:Redis", failure.Message);
        Assert.Contains("Lari:Access:Cache:Mode", failure.Message);
    }

    [Fact]
    public void AnOutOfRangeValueStopsTheStartAndNamesTheKey()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => Build(("Lari:Access:Cache:L2TtlSeconds", "9999")));

        Assert.Contains("L2TtlSeconds", failure.Message);
    }

}
