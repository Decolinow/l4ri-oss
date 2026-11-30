using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Skills.Application;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// Composition helpers for the library-owned DefaultAgent orchestration
/// surface. Hosts still choose when and with which model to register the
/// built-in agent; this extension wires the reusable topology, knowledge-base
/// and runtime-placeholder services.
/// </summary>
public static class AgentOrchestrationServiceExtensions
{
    /// <summary>
    /// Registers the services required by the built-in DefaultAgent and by
    /// every host agent that participates in first-level routing.
    /// </summary>
    public static IServiceCollection AddLariAgentOrchestration(
        this IServiceCollection services,
        AgentRoutingContextOptions? routingContextOptions = null)
    {
        services.TryAddSingleton(routingContextOptions ?? new AgentRoutingContextOptions());
        services.TryAddSingleton<IAgentKnowledgeBaseResolver, DefaultAgentKnowledgeBaseResolver>();
        services.TryAddSingleton<IAgentTopologyResolver, DefaultAgentTopologyResolver>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IRuntimePlaceholderProvider, DefaultAgentRoutingPlaceholderProvider>());
        // Defensive fallback: AgentSkillIndexPlaceholderProvider needs
        // ISkillCatalog resolvable even for a host that calls this method
        // without also calling AddSkills(). A no-op if AddSkills() already
        // registered a real implementation (TryAddSingleton).
        services.TryAddSingleton<ISkillCatalog>(
            _ => new InMemorySkillCatalog(BuiltInSkillDefinitions.All()));
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IRuntimePlaceholderProvider, AgentSkillIndexPlaceholderProvider>());
        services.TryAddSingleton<DefaultAgentRegistrationService>();

        return services;
    }

    /// <summary>
    /// Ensures the shared built-in DefaultAgent exists in the configured
    /// registry. This is intentionally explicit so hosts can provide their
    /// model/chat-client settings at startup.
    /// </summary>
    public static ValueTask<AgentDefinition> EnsureLariDefaultAgentAsync(
        this IServiceProvider services,
        DefaultAgentOptions? options = null,
        CancellationToken cancellationToken = default)
        => services
            .GetRequiredService<DefaultAgentRegistrationService>()
            .EnsureRegisteredAsync(options, cancellationToken);
}
