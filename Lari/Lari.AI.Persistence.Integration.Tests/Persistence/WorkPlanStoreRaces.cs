using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Races that only a durable store can lose.</summary>
internal static class WorkPlanStoreRaces
{
    public static async Task AssertAsync(IWorkPlanStore store, CancellationToken cancellationToken)
    {
        var tenant = "tenant-" + Guid.NewGuid().ToString("N");
        var now = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var plan = await store.CreateAsync(
            new WorkPlan(WorkPlan.NewId(), tenant, "user-1", "Race", "Race", Guid.NewGuid(), now), cancellationToken);

        var updates = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Task.Run(async () => await store.TryUpdateAsync(plan with { Title = "writer " + i }, plan.Version, cancellationToken), cancellationToken)));
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            Task.Run(async () => await store.AppendEventAsync(
                new PlanEvent(tenant, plan.Id, PlanEventKind.Edited, now, "event " + i), cancellationToken), cancellationToken)));

        Assert.Single(updates, u => u is not null);
        var events = await store.ListEventsAsync(tenant, plan.Id, cancellationToken: cancellationToken);
        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), events.Select(e => e.Sequence));
    }
}
