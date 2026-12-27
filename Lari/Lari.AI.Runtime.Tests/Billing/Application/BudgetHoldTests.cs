using System.Diagnostics.Metrics;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>The budget check and the hold are one atomic operation of a hold store shared by the replicas.</summary>
public sealed class BudgetHoldTests
{
    private const string Tenant = "t1";
    private static readonly DateTimeOffset Now = new(DateTimeOffset.UtcNow.Year, DateTimeOffset.UtcNow.Month, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeProvider SharedClock = new MovableClock(Now);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class MovableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Value { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Value;
    }

    /// <summary>A ledger whose first sum is a stale read: it shows 40 tokens where 50 are committed, as a read made before another replica committed.</summary>
    private sealed class StaleFirstReadLedger(InMemoryEmbeddingUsageStore inner) : IEmbeddingUsageStore
    {
        private int _sums;

        public int Sums => Volatile.Read(ref _sums);

        public bool StaleFirst { get; set; } = true;

        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default)
            => inner.RecordAsync(record, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null,
            DateTimeOffset? until = null, int limit = 5000, CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);

        public ValueTask<IReadOnlyList<UsageLedgerTotal>> SumAsync(
            string tenantId, DateTimeOffset? since = null, DateTimeOffset? untilExclusive = null, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _sums) == 1 && StaleFirst)
            {
                return ValueTask.FromResult<IReadOnlyList<UsageLedgerTotal>>([new UsageLedgerTotal("u1", null, "USD", 40, 0m)]);
            }

            return inner.SumAsync(tenantId, since, untilExclusive, cancellationToken);
        }
    }

    private static LariBudget TokenBudget(decimal limit, string? user = null, string? agent = null, bool unlimited = false)
        => new(Guid.NewGuid(), Tenant, user, BudgetLimitType.Tokens, limit, BudgetPeriod.Monthly, AgentId: agent, IsUnlimited: unlimited);

    private static async Task<InMemoryBudgetStore> BudgetsAsync(params LariBudget[] budgets)
    {
        var store = new InMemoryBudgetStore();
        foreach (var budget in budgets)
        {
            await store.UpsertAsync(budget, Ct);
        }

        return store;
    }

    private static BudgetService Service(
        InMemoryBudgetStore budgets, IBudgetReservationStore holds, IEmbeddingUsageStore? ledger = null, TimeProvider? clock = null,
        BudgetHoldOptions? options = null)
        => new(budgets, ledger, usageCacheTtl: TimeSpan.Zero, clock: clock ?? SharedClock, reservationStore: holds, holdOptions: options);

    [Fact]
    public async Task ParallelCallsOnTwoServices_NeverExceedTheLimit()
    {
        var budgets = await BudgetsAsync(TokenBudget(100));
        var holds = new InMemoryBudgetReservationStore(SharedClock);
        var services = new[] { Service(budgets, holds), Service(budgets, holds) };

        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(index => Task.Run(async () =>
        {
            try
            {
                await services[index % 2].ReserveTokensAsync(Tenant, "u1", null, 10, Ct);
                return true;
            }
            catch (LariException exception) when (exception.Category == LariErrorCategory.BudgetExceeded)
            {
                return false;
            }
        }, Ct)));

        Assert.Equal(10, results.Count(accepted => accepted));
    }

    [Fact]
    public async Task ReserveTokens_RefusalMessageNamesTheHeldAndTheRemaining()
    {
        var budgets = await BudgetsAsync(TokenBudget(100));
        var service = Service(budgets, new InMemoryBudgetReservationStore(SharedClock));
        await service.ReserveTokensAsync(Tenant, "u1", null, 60, Ct);

        var exception = await Assert.ThrowsAsync<LariException>(async () => await service.ReserveTokensAsync(Tenant, "u1", null, 60, Ct));

        Assert.Contains("Held: 60", exception.Message);
        Assert.Contains("Remaining: 40", exception.Message);
        Assert.Contains("Scope: Tenant", exception.Message);
    }

    [Fact]
    public async Task ReserveTokens_VerifiesWithAFreshReadNearTheLimit()
    {
        // The first committed read is stale (it shows 40 where another replica has committed 50 and released its hold in between). The hold of 55
        // leaves 5 of 100 by that read, inside the verification band, so a second read sees the committed 50 and refuses the call.
        var budgets = await BudgetsAsync(TokenBudget(100));
        var inner = new InMemoryEmbeddingUsageStore();
        await inner.RecordAsync(new EmbeddingUsageRecord(Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 50, Timestamp: Now.AddMinutes(-1)), Ct);
        var ledger = new StaleFirstReadLedger(inner);
        var holds = new InMemoryBudgetReservationStore(SharedClock);
        var service = Service(budgets, holds, ledger);

        await Assert.ThrowsAsync<LariException>(async () => await service.ReserveTokensAsync(Tenant, "u1", null, 55, Ct));

        Assert.Equal(2, ledger.Sums);
        Assert.Equal(0m, await holds.SumLiveAsync(Tenant, null, null, BudgetHoldUnit.Tokens, "", Now, Ct));
    }

    [Fact]
    public async Task ReserveTokens_FarFromTheLimit_SkipsTheSecondRead()
    {
        var budgets = await BudgetsAsync(TokenBudget(1_000_000));
        var ledger = new StaleFirstReadLedger(new InMemoryEmbeddingUsageStore()) { StaleFirst = false };
        var service = Service(budgets, new InMemoryBudgetReservationStore(SharedClock), ledger);

        await service.ReserveTokensAsync(Tenant, "u1", null, 1_000, Ct);

        Assert.Equal(1, ledger.Sums);
    }

    [Fact]
    public async Task ReleaseKeepUntilExpiry_ExtendsTheHold()
    {
        var clock = new MovableClock(Now);
        var budgets = await BudgetsAsync(TokenBudget(100));
        var holds = new InMemoryBudgetReservationStore(clock);
        var service = Service(budgets, holds, clock: clock, options: new BudgetHoldOptions { Ttl = TimeSpan.FromMinutes(2), OutboxHold = TimeSpan.FromMinutes(10) });
        var tokenBudget = (await budgets.ListAsync(Tenant, Ct)).Single();
        var reservation = await service.ReserveTokensAsync(Tenant, "u1", null, 60, Ct);

        await service.ReleaseReservationAsync(reservation, BudgetReleaseMode.KeepUntilExpiry, Ct);

        // The ledger row is only in the outbox: the budget still remembers the call.
        Assert.Equal(60, await service.GetHeldTokensAsync(tokenBudget, Ct));
        await Assert.ThrowsAsync<LariException>(async () => await service.ReserveTokensAsync(Tenant, "u1", null, 60, Ct));

        clock.Value = Now.AddMinutes(5);
        Assert.Equal(60, await service.GetHeldTokensAsync(tokenBudget, Ct));
        clock.Value = Now.AddMinutes(11);
        Assert.Equal(0, await service.GetHeldTokensAsync(tokenBudget, Ct));
        await service.ReserveTokensAsync(Tenant, "u1", null, 60, Ct);
    }

    [Fact]
    public async Task ReleaseCommitted_DropsTheHold()
    {
        var budgets = await BudgetsAsync(TokenBudget(100));
        var service = Service(budgets, new InMemoryBudgetReservationStore(SharedClock));
        var reservation = await service.ReserveTokensAsync(Tenant, "u1", null, 60, Ct);

        await service.ReleaseReservationAsync(reservation, BudgetReleaseMode.Committed, Ct);
        await service.ReleaseReservationAsync(reservation, Ct);

        await service.ReserveTokensAsync(Tenant, "u1", null, 60, Ct);
    }

    [Fact]
    public async Task TheHoldLapsesAfterTheTtl()
    {
        var clock = new MovableClock(Now);
        var budgets = await BudgetsAsync(TokenBudget(100));
        var service = Service(budgets, new InMemoryBudgetReservationStore(clock), clock: clock, options: new BudgetHoldOptions { Ttl = TimeSpan.FromMinutes(2) });
        await service.ReserveTokensAsync(Tenant, "u1", null, 60, Ct);

        clock.Value = Now.AddMinutes(3);

        await service.ReserveTokensAsync(Tenant, "u1", null, 60, Ct);
    }

    [Fact]
    public async Task UnlimitedBudgetsDoNotBlockAndNoHoldIsStoredWithoutABudget()
    {
        var budgets = await BudgetsAsync(TokenBudget(0, unlimited: true));
        var holds = new InMemoryBudgetReservationStore(SharedClock);
        var service = Service(budgets, holds);

        var reservation = await service.ReserveTokensAsync(Tenant, "u1", null, 1_000_000, Ct);

        Assert.Null(reservation.ExpiresAt);
        Assert.Empty(await holds.ListLiveAsync(Tenant, Now, Ct));
        await service.ReleaseReservationAsync(reservation, Ct);
    }

    [Fact]
    public async Task ReserveUpTo_TwoServicesShareTheHeadroom()
    {
        var budgets = await BudgetsAsync(TokenBudget(100));
        var holds = new InMemoryBudgetReservationStore(SharedClock);
        var first = Service(budgets, holds);
        var second = Service(budgets, holds);

        var a = await first.ReserveUpToAsync(Tenant, "u1", null, 70, 1, TimeSpan.FromMinutes(5), Ct);
        var b = await second.ReserveUpToAsync(Tenant, "u1", null, 70, 1, TimeSpan.FromMinutes(5), Ct);

        Assert.Equal(70, a.Tokens);
        Assert.Equal(30, b.Tokens);
        await Assert.ThrowsAsync<LariException>(async () => await first.ReserveUpToAsync(Tenant, "u1", null, 10, 1, TimeSpan.FromMinutes(5), Ct));
        Assert.Equal(0, (await first.GetHeadroomAsync(Tenant, "u1", null, Ct)).Tokens);
    }

    [Fact]
    public async Task ReserveUsdUpTo_HoldsUsdAndReducesTheUsdHeadroom()
    {
        var budgets = await BudgetsAsync(new LariBudget(Guid.NewGuid(), Tenant, null, BudgetLimitType.Currency, 10m, BudgetPeriod.Monthly, Currency: "USD"));
        var holds = new InMemoryBudgetReservationStore(SharedClock);
        var service = Service(budgets, holds);

        var reservation = await service.ReserveUsdUpToAsync(Tenant, "u1", null, 25m, 0.01m, TimeSpan.FromMinutes(5), Ct);

        Assert.Equal(10m, reservation.Cost);
        Assert.Equal(0m, (await service.GetHeadroomAsync(Tenant, "u1", null, Ct)).Usd);
        await service.ReleaseGenerationReservationAsync(reservation, BudgetReleaseMode.Committed, Ct);
        Assert.Equal(10m, (await service.GetHeadroomAsync(Tenant, "u1", null, Ct)).Usd);
    }

    [Fact]
    public async Task ParallelCallsWithRoomForOne_OnlyOneIsAdmittedAndTheOthersAreRefusedBeforeTheyStart()
    {
        var budgets = await BudgetsAsync(new LariBudget(Guid.NewGuid(), Tenant, null, BudgetLimitType.Currency, 10m, BudgetPeriod.Monthly, Currency: "USD"));
        var holds = new InMemoryBudgetReservationStore(SharedClock);
        var services = new[] { Service(budgets, holds), Service(budgets, holds) };

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 16).Select(index => Task.Run(async () =>
        {
            try
            {
                // Each call needs 6 of the 10 USD: the room is enough for one call, never for two.
                await services[index % 2].ReserveUsdUpToAsync(Tenant, "u1", null, 6m, 6m, TimeSpan.FromMinutes(5), Ct);
                return true;
            }
            catch (LariException exception) when (exception.Category == LariErrorCategory.BudgetExceeded)
            {
                return false;
            }
        }, Ct)));

        Assert.Single(outcomes, admitted => admitted);
        Assert.Equal(4m, (await services[0].GetHeadroomAsync(Tenant, "u1", null, Ct)).Usd);
    }

    [Fact]
    public async Task GenerationCostHoldsAreSharedAndCaseInsensitiveOnTheCurrency()
    {
        var budgets = await BudgetsAsync(new LariBudget(Guid.NewGuid(), Tenant, null, BudgetLimitType.Currency, 10m, BudgetPeriod.Monthly, Currency: "usd"));
        var holds = new InMemoryBudgetReservationStore(SharedClock);
        var first = Service(budgets, holds);
        var second = Service(budgets, holds);

        await first.ReserveGenerationCostAsync(Tenant, "u1", null, 6m, "USD", Ct);

        await Assert.ThrowsAsync<LariException>(async () => await second.ReserveGenerationCostAsync(Tenant, "u1", null, 6m, "Usd", Ct));
    }

    private sealed class ThrowingStore : IBudgetReservationStore
    {
        public ValueTask<BudgetHoldResult> TryHoldAsync(BudgetHold hold, IReadOnlyList<BudgetHoldConstraint> constraints, BudgetHoldMode mode, decimal minimum, CancellationToken cancellationToken = default)
            => throw new TimeoutException("the shared store is down");

        public ValueTask ReleaseAsync(string tenantId, Guid holdId, CancellationToken cancellationToken = default) => throw new TimeoutException();

        public ValueTask ExtendAsync(string tenantId, Guid holdId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) => throw new TimeoutException();

        public ValueTask<decimal> SumLiveAsync(string tenantId, string? userId, string? agentId, BudgetHoldUnit unit, string currency, DateTimeOffset now, CancellationToken cancellationToken = default)
            => throw new TimeoutException();

        public ValueTask<IReadOnlyList<BudgetHold>> ListLiveAsync(string tenantId, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new TimeoutException();
    }

    [Fact]
    public async Task StoreDown_FallsBackToLocalAndCounts()
    {
        var fallbacks = 0L;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Name == "lari.budget.holds.fallback")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "to" && Equals(tag.Value, "local"))
                {
                    Interlocked.Add(ref fallbacks, measurement);
                }
            }
        });
        listener.Start();

        var budgets = await BudgetsAsync(TokenBudget(100));
        var store = new FailoverBudgetReservationStore(new ThrowingStore(), new InMemoryBudgetReservationStore(SharedClock));
        var service = Service(budgets, store);

        var reservation = await service.ReserveTokensAsync(Tenant, "u1", null, 60, Ct);

        // The call goes on, the hold lives in this process and still counts against this process's next call.
        await Assert.ThrowsAsync<LariException>(async () => await service.ReserveTokensAsync(Tenant, "u1", null, 60, Ct));
        await service.ReleaseReservationAsync(reservation, Ct);
        await service.ReserveTokensAsync(Tenant, "u1", null, 60, Ct);
        Assert.True(Interlocked.Read(ref fallbacks) >= 2);
        // The host reads the same moment to show it on screen.
        Assert.NotNull(Lari.AI.Runtime.LariDiagnostics.LastBudgetHoldFallback("local"));
    }

    [Fact]
    public async Task ACancelledCallerIsNotAStoreOutage()
    {
        var budgets = await BudgetsAsync(TokenBudget(100));
        var local = new InMemoryBudgetReservationStore(SharedClock);
        var store = new FailoverBudgetReservationStore(new CancellingStore(), local);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await store.TryHoldAsync(
                new BudgetHold(Guid.NewGuid(), Tenant, null, null, BudgetHoldUnit.Tokens, "", 10, Now.AddMinutes(5)),
                [new BudgetHoldConstraint(null, null, 100)], BudgetHoldMode.Exact, 10, cancelled.Token));

        Assert.Empty(await local.ListLiveAsync(Tenant, Now, Ct));
        _ = budgets;
    }

    private sealed class CancellingStore : IBudgetReservationStore
    {
        public ValueTask<BudgetHoldResult> TryHoldAsync(BudgetHold hold, IReadOnlyList<BudgetHoldConstraint> constraints, BudgetHoldMode mode, decimal minimum, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException();
        }

        public ValueTask ReleaseAsync(string tenantId, Guid holdId, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask ExtendAsync(string tenantId, Guid holdId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<decimal> SumLiveAsync(string tenantId, string? userId, string? agentId, BudgetHoldUnit unit, string currency, DateTimeOffset now, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(0m);

        public ValueTask<IReadOnlyList<BudgetHold>> ListLiveAsync(string tenantId, DateTimeOffset now, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<BudgetHold>>([]);
    }

    [Fact]
    public void HoldOptionsValidateTheirRangesAndResolveTheMode()
    {
        Assert.Throws<InvalidOperationException>(() => new BudgetHoldOptions { Ttl = TimeSpan.FromSeconds(10) }.Validate());
        Assert.Throws<InvalidOperationException>(() => new BudgetHoldOptions { VerifyBandPercent = 51 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new BudgetHoldOptions { MaxPerTenant = 5 }.Validate());

        var auto = new BudgetHoldOptions();
        Assert.Equal(BudgetHoldStoreMode.Local, auto.Resolve(hasDurableProvider: false, hasRedis: true));
        Assert.Equal(BudgetHoldStoreMode.Durable, auto.Resolve(hasDurableProvider: true, hasRedis: false));
        Assert.Equal(BudgetHoldStoreMode.Redis, auto.Resolve(hasDurableProvider: true, hasRedis: true));
        var explicitRedis = new BudgetHoldOptions { Mode = BudgetHoldStoreMode.Redis };
        var failure = Assert.Throws<InvalidOperationException>(() => explicitRedis.Resolve(hasDurableProvider: true, hasRedis: false));
        Assert.Contains("ConnectionStrings:Redis", failure.Message);
        Assert.Throws<InvalidOperationException>(() => new BudgetHoldOptions { Mode = BudgetHoldStoreMode.Durable }.Resolve(false, false));
    }
}
