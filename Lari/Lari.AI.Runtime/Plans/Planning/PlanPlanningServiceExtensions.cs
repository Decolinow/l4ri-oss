using Lari.AI.Core.Plans.Ports;
using Lari.AI.Runtime.Plans.Planning;
using Lari.AI.Runtime.Plans.Verification;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registration of the planner, the reviewer and the replanner of work plans.</summary>
public static class PlanPlanningServiceExtensions
{
    /// <summary>
    /// Adds the model-based <see cref="IPlanPlanner"/> and <see cref="IPlanReplanner"/> and the <see cref="IPlanTaskVerifier"/>.
    /// It needs the plan stores and the agent runtime of the host. The planner and the reviewer default to Claude Opus, which is
    /// billed per call.
    /// </summary>
    public static IServiceCollection AddLariPlanPlanning(this IServiceCollection services, Action<PlanPlanningOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new PlanPlanningOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton<IPlanPlanner, ModelPlanPlanner>();
        services.TryAddSingleton<IPlanReplanner, ModelPlanReplanner>();
        services.TryAddSingleton<IPlanTaskVerifier, PlanTaskVerifier>();
        return services;
    }
}
