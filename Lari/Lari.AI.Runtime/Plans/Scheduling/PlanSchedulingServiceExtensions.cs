using Lari.AI.Runtime.Plans.Scheduling;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registration of the plan scheduler.</summary>
public static class PlanSchedulingServiceExtensions
{
    /// <summary>
    /// Adds the hosted plan scheduler. It needs a plan store and the agent runtime; checks and replanning come from a registered
    /// <c>IPlanTaskVerifier</c> and <c>IPlanReplanner</c>.
    /// </summary>
    public static IServiceCollection AddLariPlanScheduling(this IServiceCollection services, Action<PlanSchedulingOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new PlanSchedulingOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IPlanRunExecutor, RuntimePlanRunExecutor>();
        services.TryAddSingleton<PlanScheduler>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, PlanSchedulerHost>());
        return services;
    }

    // One scheduler instance, resolvable by its own type and run by the host.
    private sealed class PlanSchedulerHost(PlanScheduler scheduler) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => scheduler.StartAsync(cancellationToken);
        public Task StopAsync(CancellationToken cancellationToken) => scheduler.StopAsync(cancellationToken);
    }
}
