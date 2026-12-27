using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Runtime.Scheduling.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Status;

public sealed class ScheduledTriggersStatusTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheReportShowsTheLastRunOfEachTriggerOfTheTenant()
    {
        var at = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var store = new InMemoryScheduledTriggerRunStore();
        await store.SaveAsync(new ScheduledTriggerRunRecord("retention", "default", at, at.AddSeconds(3), ScheduledTriggerOutcome.Failed, "token=sk-abcdefghijklmnopqrstuvwxyz0123456789"), Ct);
        await store.SaveAsync(new ScheduledTriggerRunRecord("retention", "other", at, at.AddSeconds(1), ScheduledTriggerOutcome.Succeeded), Ct);
        await using var provider = StatusTestHost.Build([], more: services => services.AddSingleton<IScheduledTriggerRunStore>(store));

        var report = await provider.GetRequiredService<Lari.AI.Extensions.Web.Status.SystemStatusService>().GetAsync("default", includeHost: false, Ct);

        var trigger = Assert.Single(report.ScheduledTriggers!);
        Assert.Equal("retention", trigger.Name);
        Assert.Equal("Failed", trigger.Outcome);
        Assert.Equal(at, trigger.LastStartedAt);
        Assert.Equal(3, trigger.LastDurationSeconds);
        Assert.DoesNotContain("abcdefghijklmnop", trigger.Error!);
    }
}
