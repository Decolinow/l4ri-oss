using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Distribution.Redis.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Distribution.Redis.Tests.DependencyInjection;

public sealed class RedisClaimReplayStoreExtensionsTests
{
    [Fact]
    public void RegistersTheClaimReplayStoreAndOneSharedConnection()
    {
        var services = new ServiceCollection();

        services.AddLariRedisClaimReplayStore("redis.invalid:6379");

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IClaimReplayStore));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IConnectionMultiplexer));
    }

    [Fact]
    public void SharesTheConnectionWithTheDistributedLockRegistration()
    {
        var services = new ServiceCollection();

        services.AddLariRedisDistributedLock("redis.invalid:6379");
        services.AddLariRedisClaimReplayStore("redis.invalid:6379");

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IConnectionMultiplexer));
    }

    [Fact]
    public void RequiresAConnectionString()
        => Assert.ThrowsAny<ArgumentException>(() => new ServiceCollection().AddLariRedisClaimReplayStore(" "));
}
