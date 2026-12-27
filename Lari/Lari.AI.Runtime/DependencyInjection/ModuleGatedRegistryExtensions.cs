using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composes the shared module-gated agent and RAG catalog contracts.</summary>
public static class ModuleGatedRegistryExtensions
{
    /// <summary>
    /// Wraps the host-selected agent registry and RAG catalog with the shared module enablement
    /// checks. Existing interface registrations are replaced so consumers resolve one consistent
    /// gated instance; the factories keep storage selection in the host.
    /// </summary>
    public static IServiceCollection AddLariModuleGatedRegistries(
        this IServiceCollection services,
        Func<IServiceProvider, IMutableAgentRegistry> agentRegistryFactory,
        Func<IServiceProvider, IRagCatalogStore> ragCatalogStoreFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(agentRegistryFactory);
        ArgumentNullException.ThrowIfNull(ragCatalogStoreFactory);

        // Tenants' customizations of host-defined agents. A durable adapter registered earlier wins; otherwise they live in memory.
        services.TryAddSingleton<IAgentOverrideStore, InMemoryAgentOverrideStore>();
        services.TryAddSingleton(_ => new AgentDraftStore());
        services.RemoveAll<IMutableAgentRegistry>();
        services.RemoveAll<IAgentRegistry>();
        // The overlay is the outermost layer: every reader gets the host agents with the tenant's customization merged in.
        services.AddSingleton(provider =>
            new AgentOverlayRegistry(
                new ModuleGatedAgentRegistry(
                    agentRegistryFactory(provider),
                    provider.GetRequiredService<IModuleEnablementStore>()),
                provider.GetRequiredService<IAgentOverrideStore>(),
                provider.GetRequiredService<AgentDraftStore>()));
        services.AddSingleton<IMutableAgentRegistry>(provider =>
            provider.GetRequiredService<AgentOverlayRegistry>());
        services.AddSingleton<IAgentRegistry>(provider =>
            provider.GetRequiredService<IMutableAgentRegistry>());

        services.RemoveAll<IRagCatalogStore>();
        services.AddSingleton<IRagCatalogStore>(provider =>
            new ModuleGatedRagCatalogStore(
                ragCatalogStoreFactory(provider),
                provider.GetRequiredService<IModuleRegistry>(),
                provider.GetRequiredService<IModuleEnablementStore>()));

        return services;
    }
}
