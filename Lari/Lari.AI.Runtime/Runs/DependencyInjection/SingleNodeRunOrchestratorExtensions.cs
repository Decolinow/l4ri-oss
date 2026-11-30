using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the default single-node run orchestrator for a host.</summary>
public static class SingleNodeRunOrchestratorExtensions
{
    /// <summary>
    /// Adds <see cref="SingleNodeAgentRunOrchestrator"/> unless the host has
    /// already selected a different <see cref="IAgentRunOrchestrator"/>.
    /// </summary>
    public static IServiceCollection AddLariSingleNodeRunOrchestrator(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IAgentRunOrchestrator, SingleNodeAgentRunOrchestrator>();
        services.TryAddSingleton<IRunContinuationDispatcher, OrchestratorRunContinuationDispatcher>();
        return services;
    }
}
