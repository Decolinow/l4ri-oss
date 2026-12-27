using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// Budgets are summed from the ledger and the generation rows alone: a chat call counts the moment its row is written and in the
/// period of the call, there is no row cap, an unpriced row adds no cost, and a cost counts in its own currency only.
/// </summary>
public sealed class BudgetLedgerSumTests
{
    private const string Tenant = "t1";
    private static readonly DateTimeOffset Now = new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EmbeddingUsageRecord Row(DateTimeOffset at, int tokens, decimal? cost = null, string currency = "USD", string? sessionId = null, string? user = "u1")
        => new(Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, tokens, UserId: user, SessionId: sessionId, Cost: cost, Currency: currency, Timestamp: at);

    private static async Task<(BudgetService Service, InMemoryEmbeddingUsageStore Ledger, InMemoryBudgetStore Budgets)> CreateAsync(
        LariBudget budget, DateTimeOffset now)
    {
        var budgets = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        await budgets.UpsertAsync(budget, Ct);
        return (new BudgetService(budgets, ledger, usageCacheTtl: TimeSpan.Zero, clock: new FixedClock(now)), ledger, budgets);
    }

    private static LariBudget Tokens(decimal limit, BudgetPeriod period = BudgetPeriod.Monthly)
        => new(Guid.NewGuid(), Tenant, LimitType: BudgetLimitType.Tokens, Limit: limit, Period: period);

    private static LariBudget Cost(decimal limit, string currency = "USD")
        => new(Guid.NewGuid(), Tenant, LimitType: BudgetLimitType.Currency, Limit: limit, Currency: currency, Period: BudgetPeriod.Monthly);

    [Fact]
    public async Task UsageWrittenOneSecondAgoCounts()
    {
        var (service, ledger, _) = await CreateAsync(Tokens(100), Now);
        await ledger.RecordAsync(Row(Now.AddSeconds(-1), 60), Ct);

        var status = await service.GetStatusAsync(Tenant, "u1", cancellationToken: Ct);

        Assert.Equal(60m, status.CurrentUsage);
    }

    [Fact]
    public async Task ASessionCrossingAPeriodBoundaryChargesBothPeriodsByCallTime()
    {
        // The same session has a call in February and one in March: each call counts in the period of the call, not of the session.
        var (service, ledger, budgets) = await CreateAsync(Tokens(1000), new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero));
        await ledger.RecordAsync(Row(new DateTimeOffset(2026, 2, 28, 23, 59, 0, TimeSpan.Zero), 40, sessionId: "s1"), Ct);
        // Periods turn over at midnight of America/Sao_Paulo, 03:00 UTC.
        await ledger.RecordAsync(Row(new DateTimeOffset(2026, 3, 1, 3, 1, 0, TimeSpan.Zero), 7, sessionId: "s1"), Ct);

        var march = await service.GetStatusAsync(Tenant, "u1", cancellationToken: Ct);
        Assert.Equal(7m, march.CurrentUsage);

        // Seen from the last minute of February, only February's call exists in the period: the same session charges both periods.
        var februaryLedger = new InMemoryEmbeddingUsageStore();
        await februaryLedger.RecordAsync(Row(new DateTimeOffset(2026, 2, 28, 23, 59, 0, TimeSpan.Zero), 40, sessionId: "s1"), Ct);
        var february = new BudgetService(
            budgets, februaryLedger, usageCacheTtl: TimeSpan.Zero,
            clock: new FixedClock(new DateTimeOffset(2026, 2, 28, 23, 59, 30, TimeSpan.Zero)));
        Assert.Equal(40m, (await february.GetStatusesAsync(Tenant, Ct)).Single().CurrentUsage);
    }

    [Fact]
    public async Task MoreThanFiveThousandRowsAreCounted()
    {
        var (service, ledger, _) = await CreateAsync(Tokens(100_000), Now);
        for (var i = 0; i < 5_300; i++) await ledger.RecordAsync(Row(Now.AddMinutes(-i % 60), 2), Ct);

        var status = await service.GetStatusAsync(Tenant, "u1", cancellationToken: Ct);

        Assert.Equal(10_600m, status.CurrentUsage);
    }

    [Fact]
    public async Task AnUnpricedRowAddsTokensButNoCost()
    {
        var budgets = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        await budgets.UpsertAsync(Cost(10), Ct);
        await budgets.UpsertAsync(Tokens(1000), Ct);
        await ledger.RecordAsync(Row(Now, 500, cost: null), Ct);
        await ledger.RecordAsync(Row(Now, 100, cost: 2m), Ct);
        var service = new BudgetService(budgets, ledger, usageCacheTtl: TimeSpan.Zero, clock: new FixedClock(Now));

        var statuses = await service.GetStatusesAsync(Tenant, Ct);

        Assert.Equal(2m, statuses.Single(status => status.Budget.LimitType == BudgetLimitType.Currency).CurrentUsage);
        Assert.Equal(600m, statuses.Single(status => status.Budget.LimitType == BudgetLimitType.Tokens).CurrentUsage);
    }

    [Fact]
    public async Task TwoCurrenciesStaySeparate()
    {
        var budgets = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        await budgets.UpsertAsync(Cost(100, "USD"), Ct);
        await budgets.UpsertAsync(Cost(100, "EUR"), Ct);
        await ledger.RecordAsync(Row(Now, 1, cost: 5m, currency: "USD"), Ct);
        await ledger.RecordAsync(Row(Now, 1, cost: 3m, currency: "EUR"), Ct);
        await ledger.RecordAsync(Row(Now, 1, cost: 4m, currency: " "), Ct); // blank means USD
        var service = new BudgetService(budgets, ledger, usageCacheTtl: TimeSpan.Zero, clock: new FixedClock(Now));

        var statuses = await service.GetStatusesAsync(Tenant, Ct);

        Assert.Equal(9m, statuses.Single(status => status.Budget.Currency == "USD").CurrentUsage);
        Assert.Equal(3m, statuses.Single(status => status.Budget.Currency == "EUR").CurrentUsage);
    }

    [Fact]
    public async Task ALifetimeBudgetCountsEveryRow()
    {
        var (service, ledger, _) = await CreateAsync(Tokens(1000, BudgetPeriod.Lifetime), Now);
        await ledger.RecordAsync(Row(Now.AddYears(-3), 30), Ct);
        await ledger.RecordAsync(Row(Now, 12), Ct);

        Assert.Equal(42m, (await service.GetStatusesAsync(Tenant, Ct)).Single().CurrentUsage);
    }

    [Fact]
    public async Task AHostWithoutALedgerStoreReadsZero()
    {
        var budgets = new InMemoryBudgetStore();
        await budgets.UpsertAsync(Tokens(10), Ct);

        var status = (await new BudgetService(budgets, clock: new FixedClock(Now)).GetStatusesAsync(Tenant, Ct)).Single();

        Assert.Equal(0m, status.CurrentUsage);
        Assert.False(status.IsExceeded);
    }

    [Fact]
    public async Task OtherTenantsAndOtherUsersDoNotCount()
    {
        var budgets = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        await budgets.UpsertAsync(Tokens(1000) with { UserId = "u1" }, Ct);
        await ledger.RecordAsync(Row(Now, 10, user: "u1"), Ct);
        await ledger.RecordAsync(Row(Now, 99, user: "u2"), Ct);
        await ledger.RecordAsync(Row(Now, 77) with { TenantId = "other" }, Ct);
        var service = new BudgetService(budgets, ledger, usageCacheTtl: TimeSpan.Zero, clock: new FixedClock(Now));

        Assert.Equal(10m, (await service.GetStatusesAsync(Tenant, Ct)).Single().CurrentUsage);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
