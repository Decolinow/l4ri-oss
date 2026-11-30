using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composes the shared distributed run orchestrator and recovery worker.</summary>
public static class DistributedRunOrchestrationExtensions
{
    /// <summary>
    /// Registers distributed run processing and abandoned-run recovery. The host remains
    /// responsible for calling this only when durable run storage and a distributed lease provider
    /// are configured.
    /// </summary>
    public static IServiceCollection AddLariDistributedRunOrchestration(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IAgentRunOrchestrator, DistributedAgentRunOrchestrator>();
        services.TryAddSingleton<IRunContinuationDispatcher, OrchestratorRunContinuationDispatcher>();
        services.AddHostedService<AbandonedRunRecoveryService>();
        return services;
    }
}
