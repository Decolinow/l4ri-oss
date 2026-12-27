using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Runtime.Plans.Tools;

/// <summary>Registration of the plan tools.</summary>
public static class PlanToolRegistrationExtensions
{
    /// <summary>
    /// Adds the plan tools to the host's in-memory tool registry; call it beside <c>RegisterLariCoreAgentToolsAsync</c>. It needs the
    /// plan stores. <c>plan_start</c> is added only when an <see cref="IPlanPlanner"/> is registered.
    /// </summary>
    public static async Task RegisterLariPlanToolsAsync(this IServiceProvider serviceProvider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        var registry = serviceProvider.GetRequiredService<InMemoryToolRegistry>();
        var settings = serviceProvider.GetRequiredService<IPlanSettingsStore>();
        var runs = serviceProvider.GetRequiredService<IRunStore>();
        var agents = serviceProvider.GetRequiredService<IAgentRegistry>();
        var options = serviceProvider.GetService<PlanOptions>();

        await registry.RegisterAsync(
            new PlanModelTools(
                serviceProvider.GetRequiredService<IWorkPlanStore>(), settings, runs, agents,
                serviceProvider.GetRequiredService<IAgentAccessPolicy>(), registry, options,
                serviceProvider.GetService<TimeProvider>(), serviceProvider.GetService<IPlanUpdateNotifier>()),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (serviceProvider.GetService<IPlanPlanner>() is { } planner)
        {
            await registry.RegisterAsync(
                new PlanStartTool(planner, runs, agents, settings, options),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }
}
