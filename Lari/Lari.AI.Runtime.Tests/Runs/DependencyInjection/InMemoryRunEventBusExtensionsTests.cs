using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.DependencyInjection;

public sealed class InMemoryRunEventBusExtensionsTests
{
    [Fact]
    public void RegistersTheDefaultBusAndInformationalDescriptorOnce()
    {
        var services = new ServiceCollection();

        services.AddLariInMemoryRunEventBus();
        services.AddLariInMemoryRunEventBus();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IRunEventBus));
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(ModuleDescriptor)
            && descriptor.ImplementationInstance is ModuleDescriptor module
            && module.Name == "in-memory-eventbus");

        using var provider = services.BuildServiceProvider();
        Assert.IsType<InMemoryRunEventBus>(provider.GetRequiredService<IRunEventBus>());
        var moduleDescriptor = provider.GetServices<ModuleDescriptor>()
            .Single(module => module.Name == "in-memory-eventbus");
        Assert.Equal(ModuleCategory.EventBus, moduleDescriptor.Category);
        Assert.Equal("In-Memory Event Bus", moduleDescriptor.DisplayName);
    }

    [Fact]
    public void PreservesAHostProvidedBusWithoutAdvertisingTheInMemoryDefault()
    {
        var hostBus = Mock.Of<IRunEventBus>();
        var services = new ServiceCollection();
        services.AddSingleton(hostBus);

        services.AddLariInMemoryRunEventBus();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IRunEventBus));
        Assert.DoesNotContain(services, descriptor =>
            descriptor.ServiceType == typeof(ModuleDescriptor)
            && descriptor.ImplementationInstance is ModuleDescriptor module
            && module.Name == "in-memory-eventbus");

        using var provider = services.BuildServiceProvider();
        Assert.Same(hostBus, provider.GetRequiredService<IRunEventBus>());
    }
}
