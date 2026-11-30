using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.DependencyInjection;

public sealed class InMemoryRunCancellationStoreExtensionsTests
{
    [Fact]
    public void RegistersTheInMemoryStoreOnce()
    {
        var services = new ServiceCollection();

        services.AddLariInMemoryRunCancellationStore();
        services.AddLariInMemoryRunCancellationStore();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IRunCancellationStore));
        using var provider = services.BuildServiceProvider();
        Assert.IsType<InMemoryRunCancellationStore>(provider.GetRequiredService<IRunCancellationStore>());
    }

    [Fact]
    public void PreservesAHostProvidedCancellationStore()
    {
        var hostStore = Mock.Of<IRunCancellationStore>();
        var services = new ServiceCollection();
        services.AddSingleton(hostStore);

        services.AddLariInMemoryRunCancellationStore();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IRunCancellationStore));
        using var provider = services.BuildServiceProvider();
        Assert.Same(hostStore, provider.GetRequiredService<IRunCancellationStore>());
    }
}
