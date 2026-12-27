namespace Lari.AI.Core.Plans.Ports;

/// <summary>Tells watchers that a plan changed, so they read it again. Every writer of a plan calls it when one is registered.</summary>
public interface IPlanUpdateNotifier
{
    /// <summary>A plan was stored with <paramref name="version"/>.</summary>
    ValueTask PlanUpdatedAsync(string tenantId, string planId, long version, IReadOnlyList<string> changedTaskIds, CancellationToken cancellationToken = default);
}
