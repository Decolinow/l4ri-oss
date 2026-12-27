using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Billing;

/// <summary>
/// Behavioral contract every <see cref="IBudgetReservationStore"/> adapter must satisfy, independent of backing storage. Subclass and
/// implement <see cref="CreateStoreAsync"/>; return <c>null</c> when the backing infrastructure is not reachable so the tests skip.
/// Each test uses its own tenant, so a shared database needs no cleanup between them.
/// </summary>
public abstract class BudgetReservationStoreContractTests : IAsyncLifetime
{
    private IBudgetReservationStore? _store;

    protected abstract Task<IBudgetReservationStore?> CreateStoreAsync();

    /// <summary>
    /// A second instance of the adapter over the same backing storage (another replica). The default returns the same instance, which is the
    /// right answer for a process-local store.
    /// </summary>
    protected virtual Task<IBudgetReservationStore?> CreateSecondInstanceAsync(IBudgetReservationStore first)
        => Task.FromResult<IBudgetReservationStore?>(first);

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IBudgetReservationStore Store
    {
        get
        {
            if (_store is null)
            {
                Assert.Skip("The budget reservation store's backing infrastructure is not reachable.");
            }

            return _store!;
        }
    }

    private static string NewTenant() => "tenant-" + Guid.NewGuid().ToString("N");

    private static BudgetHold Hold(
        string tenant, decimal amount, string? user = "user-1", string? agent = null,
        BudgetHoldUnit unit = BudgetHoldUnit.Tokens, string currency = "", DateTimeOffset? expiresAt = null)
        => new(Guid.NewGuid(), tenant, user, agent, unit, currency, amount, expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(10));

    private static BudgetHoldConstraint Constraint(decimal headroom, string? user = null, string? agent = null)
        => new(user, agent, headroom);

    private static Task<BudgetHoldResult> TryAsync(
        IBudgetReservationStore store, BudgetHold hold, decimal headroom, string? constraintUser = null, string? constraintAgent = null)
        => store.TryHoldAsync(hold, [Constraint(headroom, constraintUser, constraintAgent)], BudgetHoldMode.Exact, hold.Amount, Ct).AsTask();

    private static Task<decimal> SumAsync(
        IBudgetReservationStore store, string tenant, string? user = null, string? agent = null,
        BudgetHoldUnit unit = BudgetHoldUnit.Tokens, string currency = "")
        => store.SumLiveAsync(tenant, user, agent, unit, currency, DateTimeOffset.UtcNow, Ct).AsTask();

    [Fact]
    public async Task Hold_IsSummed()
    {
        var tenant = NewTenant();
        var result = await TryAsync(Store, Hold(tenant, 40), 100);

        Assert.True(result.Accepted);
        Assert.Equal(40m, result.Granted);
        Assert.Equal(40m, await SumAsync(Store, tenant));
    }

    [Fact]
    public async Task Release_RemovesIt()
    {
        var tenant = NewTenant();
        var hold = Hold(tenant, 40);
        await TryAsync(Store, hold, 100);

        await Store.ReleaseAsync(tenant, hold.Id, Ct);

        Assert.Equal(0m, await SumAsync(Store, tenant));
    }

    [Fact]
    public async Task ReleaseTwice_IsHarmless()
    {
        var tenant = NewTenant();
        var hold = Hold(tenant, 40);
        await TryAsync(Store, hold, 100);

        await Store.ReleaseAsync(tenant, hold.Id, Ct);
        await Store.ReleaseAsync(tenant, hold.Id, Ct);
        await Store.ReleaseAsync(tenant, Guid.NewGuid(), Ct);

        Assert.Equal(0m, await SumAsync(Store, tenant));
    }

    [Fact]
    public async Task ExpiredHold_IsNotSummed()
    {
        var tenant = NewTenant();
        await TryAsync(Store, Hold(tenant, 40, expiresAt: DateTimeOffset.UtcNow.AddSeconds(30)), 100);

        Assert.Equal(40m, await SumAsync(Store, tenant));
        Assert.Equal(0m, await Store.SumLiveAsync(tenant, null, null, BudgetHoldUnit.Tokens, "", DateTimeOffset.UtcNow.AddMinutes(5), Ct));
        Assert.Empty(await Store.ListLiveAsync(tenant, DateTimeOffset.UtcNow.AddMinutes(5), Ct));
    }

    [Fact]
    public async Task ExpiredHold_DoesNotCountAgainstANewHold()
    {
        var tenant = NewTenant();
        await TryAsync(Store, Hold(tenant, 90, expiresAt: DateTimeOffset.UtcNow.AddMilliseconds(300)), 100);
        await Task.Delay(1500, Ct);

        var result = await TryAsync(Store, Hold(tenant, 90), 100);

        Assert.True(result.Accepted);
    }

    [Fact]
    public async Task ExtendMovesTheExpiryLaterNeverEarlier()
    {
        var tenant = NewTenant();
        var hold = Hold(tenant, 40, expiresAt: DateTimeOffset.UtcNow.AddSeconds(30));
        await TryAsync(Store, hold, 100);

        await Store.ExtendAsync(tenant, hold.Id, DateTimeOffset.UtcNow.AddMinutes(30), Ct);
        await Store.ExtendAsync(tenant, hold.Id, DateTimeOffset.UtcNow.AddSeconds(5), Ct);

        Assert.Equal(40m, await Store.SumLiveAsync(tenant, null, null, BudgetHoldUnit.Tokens, "", DateTimeOffset.UtcNow.AddMinutes(5), Ct));
        await Store.ExtendAsync(tenant, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(30), Ct);
    }

    [Fact]
    public async Task TenantsAreIsolated()
    {
        var first = NewTenant();
        var second = NewTenant();
        await TryAsync(Store, Hold(first, 90), 100);

        Assert.True((await TryAsync(Store, Hold(second, 90), 100)).Accepted);
        Assert.Equal(90m, await SumAsync(Store, first));
        Assert.Equal(90m, await SumAsync(Store, second));
    }

    [Fact]
    public async Task ManyHolds_SumCorrectly()
    {
        var tenant = NewTenant();
        for (var i = 0; i < 50; i++)
        {
            Assert.True((await TryAsync(Store, Hold(tenant, 2), 1000)).Accepted);
        }

        Assert.Equal(100m, await SumAsync(Store, tenant));
        Assert.Equal(50, (await Store.ListLiveAsync(tenant, DateTimeOffset.UtcNow, Ct)).Count);
    }

    [Fact]
    public async Task TryHold_RefusesWhenTheConstraintWouldBeCrossed()
    {
        var tenant = NewTenant();
        await TryAsync(Store, Hold(tenant, 60), 100);

        var result = await TryAsync(Store, Hold(tenant, 60), 100);

        Assert.False(result.Accepted);
        Assert.Equal(0, result.FailedConstraint);
        Assert.Equal(60m, result.HeldAtDecision);
        Assert.Equal(60m, await SumAsync(Store, tenant));
    }

    [Fact]
    public async Task TryHold_AcceptsExactlyTheHeadroom()
    {
        var tenant = NewTenant();

        Assert.True((await TryAsync(Store, Hold(tenant, 100), 100)).Accepted);
        Assert.False((await TryAsync(Store, Hold(tenant, 1), 100)).Accepted);
    }

    [Fact]
    public async Task TryHold_WideBudgetCountsNarrowHolds()
    {
        var tenant = NewTenant();
        await TryAsync(Store, Hold(tenant, 50, user: "user-a"), 1000);
        await TryAsync(Store, Hold(tenant, 30, user: "user-b"), 1000);

        // A tenant budget (any user) counts the holds of every user; a user budget counts only that user's.
        Assert.False((await TryAsync(Store, Hold(tenant, 30, user: "user-a"), 100)).Accepted);
        Assert.True((await TryAsync(Store, Hold(tenant, 30, user: "user-a"), 100, constraintUser: "user-a")).Accepted);
        Assert.Equal(80m, await SumAsync(Store, tenant, user: "user-a"));
        Assert.Equal(110m, await SumAsync(Store, tenant));
    }

    [Fact]
    public async Task TryHold_AgentBudgetCountsOnlyThatAgent()
    {
        var tenant = NewTenant();
        await TryAsync(Store, Hold(tenant, 70, agent: "agent-a"), 1000);
        await TryAsync(Store, Hold(tenant, 20, agent: "agent-b"), 1000);

        Assert.False((await TryAsync(Store, Hold(tenant, 40, agent: "agent-a"), 100, constraintAgent: "agent-a")).Accepted);
        Assert.True((await TryAsync(Store, Hold(tenant, 40, agent: "agent-b"), 100, constraintAgent: "agent-b")).Accepted);
    }

    [Fact]
    public async Task TryHold_AllConstraintsMustPass()
    {
        var tenant = NewTenant();
        var hold = Hold(tenant, 30);

        var result = await Store.TryHoldAsync(hold, [Constraint(100), Constraint(20, user: "user-1")], BudgetHoldMode.Exact, 30, Ct);

        Assert.False(result.Accepted);
        Assert.Equal(1, result.FailedConstraint);
        Assert.Equal(0m, await SumAsync(Store, tenant));
    }

    [Fact]
    public async Task TryHold_TokensAndCurrencyAreSeparateUnits()
    {
        var tenant = NewTenant();
        await TryAsync(Store, Hold(tenant, 90), 100);

        var usd = await TryAsync(Store, Hold(tenant, 90, unit: BudgetHoldUnit.Currency, currency: "usd"), 100);
        var eur = await TryAsync(Store, Hold(tenant, 90, unit: BudgetHoldUnit.Currency, currency: "EUR"), 100);

        Assert.True(usd.Accepted);
        Assert.True(eur.Accepted);
        Assert.False((await TryAsync(Store, Hold(tenant, 20, unit: BudgetHoldUnit.Currency, currency: "USD"), 100)).Accepted);
        Assert.Equal(90m, await SumAsync(Store, tenant, unit: BudgetHoldUnit.Currency, currency: "Usd"));
    }

    [Fact]
    public async Task TryHold_WithoutConstraintsStoresTheHold()
    {
        var tenant = NewTenant();

        var result = await Store.TryHoldAsync(Hold(tenant, 500), [], BudgetHoldMode.Exact, 500, Ct);

        Assert.True(result.Accepted);
        Assert.Equal(500m, await SumAsync(Store, tenant));
    }

    [Fact]
    public async Task UpTo_GrantsTheRemainder()
    {
        var tenant = NewTenant();
        await TryAsync(Store, Hold(tenant, 70), 100);
        var hold = Hold(tenant, 50);

        var result = await Store.TryHoldAsync(hold, [Constraint(100)], BudgetHoldMode.UpTo, 1, Ct);

        Assert.True(result.Accepted);
        Assert.Equal(30m, result.Granted);
        Assert.Equal(100m, await SumAsync(Store, tenant));
    }

    [Fact]
    public async Task UpTo_GrantsTheRequestWhenItFits()
    {
        var tenant = NewTenant();

        var result = await Store.TryHoldAsync(Hold(tenant, 20), [Constraint(100)], BudgetHoldMode.UpTo, 1, Ct);

        Assert.True(result.Accepted);
        Assert.Equal(20m, result.Granted);
    }

    [Fact]
    public async Task UpTo_BelowMinimum_Refuses()
    {
        var tenant = NewTenant();
        await TryAsync(Store, Hold(tenant, 95), 100);

        var result = await Store.TryHoldAsync(Hold(tenant, 50), [Constraint(100)], BudgetHoldMode.UpTo, 10, Ct);

        Assert.False(result.Accepted);
        Assert.Equal(95m, await SumAsync(Store, tenant));
    }

    [Fact]
    public async Task TryHold_ParallelCallers_NeverExceedTheHeadroom()
    {
        var tenant = NewTenant();

        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(async () =>
            (await TryAsync(Store, Hold(tenant, 10), 100)).Accepted, Ct)));

        Assert.Equal(10, results.Count(accepted => accepted));
        Assert.Equal(100m, await SumAsync(Store, tenant));
    }

    [Fact]
    public async Task UpTo_ParallelCallers_GrantExactlyTheHeadroom()
    {
        var tenant = NewTenant();

        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(async () =>
            await Store.TryHoldAsync(Hold(tenant, 30), [Constraint(100)], BudgetHoldMode.UpTo, 1, Ct), Ct)));

        Assert.Equal([10m, 30m, 30m, 30m], results.Where(result => result.Accepted).Select(result => result.Granted).Order());
        Assert.Equal(100m, await SumAsync(Store, tenant));
    }

    [Fact]
    public async Task ScopeIdsThatLookLikeExpressions_AreMatchedLiterally()
    {
        var tenant = NewTenant();
        Assert.True((await TryAsync(Store, Hold(tenant, 60, user: "$user", agent: "$$agent"), 100, "$user", "$$agent")).Accepted);

        var refused = await TryAsync(Store, Hold(tenant, 60, user: "$user", agent: "$$agent"), 100, "$user", "$$agent");

        Assert.False(refused.Accepted);
        Assert.Equal(60m, refused.HeldAtDecision);
        Assert.True((await TryAsync(Store, Hold(tenant, 60, user: "$other"), 100, constraintUser: "$other")).Accepted);
        Assert.Equal(60m, await SumAsync(Store, tenant, user: "$user", agent: "$$agent"));
    }

    [Fact]
    public async Task TwoInstancesOverOneStore_ShareTheLimit()
    {
        var tenant = NewTenant();
        var second = await CreateSecondInstanceAsync(Store);
        Assert.NotNull(second);

        Assert.True((await TryAsync(Store, Hold(tenant, 60), 100)).Accepted);
        Assert.False((await TryAsync(second!, Hold(tenant, 60), 100)).Accepted);
        Assert.Equal(60m, await SumAsync(second!, tenant));
    }

    [Fact]
    public async Task TwoInstancesInParallel_NeverExceedTheHeadroom()
    {
        var tenant = NewTenant();
        var second = await CreateSecondInstanceAsync(Store);
        Assert.NotNull(second);

        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(index => Task.Run(async () =>
            (await TryAsync(index % 2 == 0 ? Store : second!, Hold(tenant, 10), 100)).Accepted, Ct)));

        Assert.Equal(10, results.Count(accepted => accepted));
    }
}
