using Lari.AI.Core.Plans.Ports;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Api.Hubs
{
    /// <summary>What a watcher of a plan receives: it reads the plan again, the message carries no content of it.</summary>
    /// <param name="PlanId">The plan.</param>
    /// <param name="Version">The stored version.</param>
    /// <param name="ChangedTaskIds">The tasks that changed; empty when only the plan did.</param>
    public sealed record PlanUpdatedWire(string PlanId, long Version, IReadOnlyList<string> ChangedTaskIds);

    /// <summary>The client method of the run hub that announces a changed plan.</summary>
    public static class PlanHubEvents
    {
        /// <summary>The SignalR client method: <c>PlanUpdated</c>.</summary>
        public const string PlanUpdated = "PlanUpdated";
    }

    /// <summary>
    /// Sends <see cref="PlanHubEvents.PlanUpdated"/> on the run hub to the connections of the plan's owner; no subscription is needed.
    /// It reaches the connections of this process (all replicas with a SignalR backplane), so a screen also reads the plan again when
    /// it reconnects. Someone who only watches the plan of another user gets no event.
    /// </summary>
    public sealed class HubPlanUpdateNotifier(IHubContext<AgentRunHub> hub, IWorkPlanStore store) : IPlanUpdateNotifier
    {
        /// <inheritdoc />
        public async ValueTask PlanUpdatedAsync(
            string tenantId, string planId, long version, IReadOnlyList<string> changedTaskIds, CancellationToken cancellationToken = default)
        {
            if (await store.GetAsync(tenantId, planId, cancellationToken) is not { } plan)
            {
                return;
            }

            await hub.Clients.User(plan.OwnerUserId)
                .SendAsync(PlanHubEvents.PlanUpdated, new PlanUpdatedWire(planId, version, changedTaskIds), cancellationToken);
        }
    }
}

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>Registration of the live plan updates.</summary>
    public static class LariPlanHubEventsExtensions
    {
        /// <summary>
        /// Announces plan changes on the run hub. Needs <c>AddLariRunHub</c> (part of <c>AddLariWebApi</c>) and a plan store.
        /// A notifier registered before is kept.
        /// </summary>
        public static IServiceCollection AddLariPlanHubEvents(this IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.TryAddSingleton<IPlanUpdateNotifier, Lari.AI.Api.Hubs.HubPlanUpdateNotifier>();
            return services;
        }
    }
}
