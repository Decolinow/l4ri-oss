using Lari.AI.Core.Runs.Ports;
using Lari.AI.Distribution.Redis.DependencyInjection;
using Lari.AI.Distribution.Redis.Runs;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Distribution.Redis.Tests.DependencyInjection;

public sealed class RedisRunCancellationStoreExtensionsTests
{
    [Fact]
    public void RegistersRedisCancellationStoreAndOneSharedConnection()
    {
        var services = new ServiceCollection();

        services.AddLariRedisRunCancellationStore("redis.invalid:6379");

        var cancellationStore = Assert.Single(services,
            descriptor => descriptor.ServiceType == typeof(IRunCancellationStore));
        Assert.Equal(typeof(RedisRunCancellationStore), cancellationStore.ImplementationType);
        Assert.Single(services,
            descriptor => descriptor.ServiceType == typeof(IConnectionMultiplexer));
    }

    [Fact]
    public void SharesConnectionWithRedisDistributedLockRegistration()
    {
        var services = new ServiceCollection();

        services.AddLariRedisDistributedLock("redis.invalid:6379");
        services.AddLariRedisRunCancellationStore("redis.invalid:6379");

        Assert.Single(services,
            descriptor => descriptor.ServiceType == typeof(IConnectionMultiplexer));
        Assert.Single(services,
            descriptor => descriptor.ServiceType == typeof(IRunCancellationStore));
    }
}
