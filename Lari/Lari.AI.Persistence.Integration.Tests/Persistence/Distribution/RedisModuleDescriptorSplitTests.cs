using Lari.AI.Core.Modules.Domain;
using Lari.AI.Distribution.Redis.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The event bus and the distributed lock each register their own descriptor (<c>redis-eventbus</c> and <c>redis-lock</c>), so a
/// host can enable or disable them independently. <c>AddLariRedisDistribution</c> registers none: the host describes Redis itself.
/// The connection multiplexer is registered lazily, so none of this needs a live Redis.
/// </summary>
public sealed class RedisModuleDescriptorSplitTests
{
    [Fact]
    public void AddLariRedisEventBus_RegistersItsOwnEventBusDescriptor()
    {
        var services = new ServiceCollection();
        services.AddLariRedisEventBus(IntegrationInfrastructure.RegistrationOnlyRedisConnection);

        using var provider = services.BuildServiceProvider();
        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>());

        Assert.Equal("redis-eventbus", descriptor.Name);
        Assert.Equal(ModuleCategory.EventBus, descriptor.Category);
    }

    [Fact]
    public void AddLariRedisDistributedLock_RegistersItsOwnNamedDescriptor()
    {
        var services = new ServiceCollection();
        services.AddLariRedisDistributedLock(IntegrationInfrastructure.RegistrationOnlyRedisConnection);

        using var provider = services.BuildServiceProvider();
        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>());

        Assert.Equal("redis-lock", descriptor.Name);
        Assert.Equal(ModuleCategory.Cache, descriptor.Category);
    }

    [Fact]
    public void AddLariRedisDistribution_RegistersNoDescriptor()
    {
        var services = new ServiceCollection();
        services.AddLariRedisDistribution(IntegrationInfrastructure.RegistrationOnlyRedisConnection);

        using var provider = services.BuildServiceProvider();

        Assert.Empty(provider.GetServices<ModuleDescriptor>());
    }
}
