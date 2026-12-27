using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>A usage row written on a later day than its own marks the rolled day dirty, so the rollup does not miss it.</summary>
public sealed class LateUsageRowTests
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private const string Tenant = "t1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

    private static async Task<InMemoryUsageRollupStore> RolledAsync(params DateOnly[] days)
    {
        var rollups = new InMemoryUsageRollupStore();
        foreach (var day in days)
        {
            await rollups.ReplaceDayAsync(new UsageRollupDay(Tenant, day, UsageRollupSchema.Current, 1, 0, Now, []), Ct);
        }

        return rollups;
    }

    private static async Task<bool> IsDirtyAsync(InMemoryUsageRollupStore rollups, DateOnly day)
        => !(await rollups.ListDayStatesAsync(Tenant, day, day, Ct)).Single().IsClean;

    [Fact]
    public async Task ALateRowMarksItsRolledDayDirtyAndALiveRowDoesNot()
    {
        var yesterday = new DateOnly(2026, 12, 14);
        var rollups = await RolledAsync(yesterday, new DateOnly(2026, 12, 13));
        var store = new InMemoryEmbeddingUsageStore();
        var writer = new UsageLedgerWriter(store, rollups: rollups, clock: new FixedClock(Now));

        await writer.WriteAsync(new EmbeddingUsageRecord(Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 5, Timestamp: Now), Ct);
        Assert.False(await IsDirtyAsync(rollups, yesterday));

        await writer.WriteAsync(new EmbeddingUsageRecord(Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 5, Timestamp: Now.AddDays(-1).AddHours(-3)), Ct);
        Assert.True(await IsDirtyAsync(rollups, yesterday));
        Assert.False(await IsDirtyAsync(rollups, new DateOnly(2026, 12, 13)));
    }

    [Fact]
    public async Task ALateRowOnADayThatWasNeverRolledIsIgnored()
    {
        var rollups = await RolledAsync();
        var writer = new UsageLedgerWriter(new InMemoryEmbeddingUsageStore(), rollups: rollups, clock: new FixedClock(Now));

        await writer.WriteAsync(new EmbeddingUsageRecord(Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 5, Timestamp: Now.AddDays(-4)), Ct);

        Assert.Empty(await rollups.ListDayStatesAsync(Tenant, DateOnly.MinValue, DateOnly.MaxValue, Ct));
    }
}
