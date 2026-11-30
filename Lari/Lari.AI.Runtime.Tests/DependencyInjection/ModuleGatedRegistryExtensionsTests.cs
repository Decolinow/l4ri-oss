using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.DependencyInjection;

public sealed class ModuleGatedRegistryExtensionsTests
{
    [Fact]
    public void AddLariModuleGatedRegistries_ReplacesRawRegistrationsAndSharesAgentInstance()
    {
        var services = new ServiceCollection();
        var rawAgentRegistry = new InMemoryAgentRegistry();
        var rawRagCatalogStore = new InMemoryRagCatalogStore();

        services.AddSingleton<IModuleEnablementStore, InMemoryModuleEnablementStore>();
        services.AddSingleton(Mock.Of<IModuleRegistry>());
        services.AddSingleton<IMutableAgentRegistry>(rawAgentRegistry);
        services.AddSingleton<IAgentRegistry>(rawAgentRegistry);
        services.AddSingleton<IRagCatalogStore>(rawRagCatalogStore);

        services.AddLariModuleGatedRegistries(
            _ => rawAgentRegistry,
            _ => rawRagCatalogStore);

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMutableAgentRegistry));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IAgentRegistry));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IRagCatalogStore));

        using var provider = services.BuildServiceProvider();
        var mutableRegistry = provider.GetRequiredService<IMutableAgentRegistry>();

        Assert.IsType<AgentOverlayRegistry>(mutableRegistry);
        Assert.Same(mutableRegistry, provider.GetRequiredService<IAgentRegistry>());
        Assert.IsType<ModuleGatedRagCatalogStore>(provider.GetRequiredService<IRagCatalogStore>());
    }
}
