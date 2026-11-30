using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Shared.Concurrency;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Shared.Concurrency.DependencyInjection;

public sealed class NoOpDistributedLockServiceExtensionsTests
{
    [Fact]
    public void RegistersNoOpDistributedLockServiceOnce()
    {
        var services = new ServiceCollection();

        services.AddLariNoOpDistributedLockService();
        services.AddLariNoOpDistributedLockService();

        var descriptor = Assert.Single(services,
            item => item.ServiceType == typeof(IDistributedLockService));
        Assert.Equal(typeof(NoOpDistributedLockService), descriptor.ImplementationType);
    }

    [Fact]
    public void PreservesHostProvidedDistributedLockService()
    {
        var hostLockService = Mock.Of<IDistributedLockService>();
        var services = new ServiceCollection();
        services.AddSingleton(hostLockService);

        services.AddLariNoOpDistributedLockService();

        Assert.Single(services, item => item.ServiceType == typeof(IDistributedLockService));
        using var provider = services.BuildServiceProvider();
        Assert.Same(hostLockService, provider.GetRequiredService<IDistributedLockService>());
    }
}
