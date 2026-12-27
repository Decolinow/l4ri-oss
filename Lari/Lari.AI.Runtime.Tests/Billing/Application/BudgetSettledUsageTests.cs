using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// A reservation reads fresh usage, but only the recent part of the period is summed again: the settled part (before the last full hour)
/// is kept for a while.
/// </summary>
public sealed class BudgetSettledUsageTests
{
    private const string Tenant = "t1";
    private static readonly DateTimeOffset Start = new(2026, 3, 20, 15, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Cut = new(2026, 3, 20, 15, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class MovableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class World
    {
        private readonly InMemoryEmbeddingUsageStore _ledger = new();

        public World()
        {
            var counting = new Mock<IEmbeddingUsageStore>();
            counting
                .Setup(store => store.SumAsync(Tenant, It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
                .Returns((string tenant, DateTimeOffset? since, DateTimeOffset? until, CancellationToken token) =>
                {
                    Reads.Add((since, until));
                    return _ledger.SumAsync(tenant, since, until, token);
                });
            Budgets.UpsertAsync(new LariBudget(Guid.NewGuid(), Tenant, LimitType: BudgetLimitType.Tokens, Limit: 1_000_000), Ct).GetAwaiter().GetResult();
            Service = new BudgetService(Budgets, counting.Object, clock: Clock);
        }

        public MovableClock Clock { get; } = new();

        public InMemoryBudgetStore Budgets { get; } = new();

        public List<(DateTimeOffset? Since, DateTimeOffset? Until)> Reads { get; } = [];

        public BudgetService Service { get; }

        public async Task RecordAsync(int tokens, DateTimeOffset at)
            => await _ledger.RecordAsync(new EmbeddingUsageRecord(Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, tokens, Timestamp: at), Ct);

        public async Task<decimal> FreshUsageAsync()
        {
            Reads.Clear();
            var headroom = await Service.GetHeadroomAsync(Tenant, null, null, Ct);
            return 1_000_000 - headroom.Tokens!.Value;
        }
    }

    [Fact]
    public async Task ASecondFreshReadSumsOnlyTheUnsettledPartAndSeesANewCall()
    {
        var world = new World();
        await world.RecordAsync(100, Start.AddDays(-5));
        await world.RecordAsync(10, Start.AddMinutes(-20));
        Assert.Equal(110, await world.FreshUsageAsync());

        await world.RecordAsync(7, world.Clock.Now);

        Assert.Equal(117, await world.FreshUsageAsync());
        Assert.Equal((Cut, (DateTimeOffset?)null), Assert.Single(world.Reads));
    }

    [Fact]
    public async Task ALateRowOfTheSettledPartIsSeenOnceTheSettledTotalExpires()
    {
        var world = new World();
        await world.RecordAsync(100, Start.AddDays(-5));
        Assert.Equal(100, await world.FreshUsageAsync());

        await world.RecordAsync(50, Start.AddDays(-2));
        Assert.Equal(100, await world.FreshUsageAsync());
        world.Clock.Now = Start.AddSeconds(61);

        Assert.Equal(150, await world.FreshUsageAsync());
    }

    [Fact]
    public async Task InvalidateUsageDropsTheSettledTotalToo()
    {
        var world = new World();
        await world.RecordAsync(100, Start.AddDays(-5));
        Assert.Equal(100, await world.FreshUsageAsync());
        await world.RecordAsync(50, Start.AddDays(-2));

        world.Service.InvalidateUsage(Tenant);

        Assert.Equal(150, await world.FreshUsageAsync());
    }
}
