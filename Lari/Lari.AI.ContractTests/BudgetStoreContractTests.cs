using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IBudgetStore"/> adapter must satisfy:
/// tenant-scoped read/write/delete, isolation, and round-tripping of the
/// fields (agent scope + token limits). Each test uses
/// a fresh random tenant id, so adapters that share infrastructure across
/// tests stay isolated.
/// </summary>
public abstract class BudgetStoreContractTests : IAsyncLifetime
{
    private IBudgetStore? _store;

    protected abstract Task<IBudgetStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task GetAsync_WhenNoBudgetExists_ReturnsNull()
    {
        var store = RequireStore();

        var budget = await store.GetAsync(
            Guid.NewGuid(),
            NewTenantId(),
            TestContext.Current.CancellationToken);

        Assert.Null(budget);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsTheBudget()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var budget = new LariBudget(
            Guid.NewGuid(),
            tenantId,
            "user-1",
            BudgetLimitType.Tokens,
            Limit: 5000,
            BudgetPeriod.Daily,
            AlertThreshold: 0.7m,
            IsActive: true,
            Currency: "TOKENS",
            AgentId: "agent-1",
            MaxTokensPerConversation: 800,
            MaxTokensPerEmbedding: 100,
            MaxTokensTotal: 5000);

        await store.UpsertAsync(budget, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(
            budget.Id,
            tenantId,
            TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(budget, loaded);
    }

    [Fact]
    public async Task ListAsync_ReturnsOnlyBudgetsForTheTenant()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var otherTenantId = NewTenantId();
        await store.UpsertAsync(
            new LariBudget(Guid.NewGuid(), tenantId, Limit: 10),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new LariBudget(Guid.NewGuid(), otherTenantId, Limit: 20),
            TestContext.Current.CancellationToken);

        var listed = await store.ListAsync(
            tenantId,
            TestContext.Current.CancellationToken);

        var match = Assert.Single(listed, budget => budget.TenantId == tenantId);
        Assert.Equal(10, match.Limit);
    }

    [Fact]
    public async Task GetAsync_ByOtherTenant_ReturnsNull()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var budget = new LariBudget(Guid.NewGuid(), tenantId, Limit: 10);
        await store.UpsertAsync(budget, TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(
            budget.Id,
            NewTenantId(),
            TestContext.Current.CancellationToken);

        Assert.Null(loaded);
    }

    [Fact]
    public async Task DeleteAsync_RemovesTheBudget()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var budget = new LariBudget(Guid.NewGuid(), tenantId, Limit: 10);
        await store.UpsertAsync(budget, TestContext.Current.CancellationToken);

        var deleted = await store.DeleteAsync(
            budget.Id,
            tenantId,
            TestContext.Current.CancellationToken);

        Assert.True(deleted);
        Assert.Null(await store.GetAsync(
            budget.Id,
            tenantId,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteAsync_WhenMissing_ReturnsFalse()
    {
        var store = RequireStore();

        var deleted = await store.DeleteAsync(
            Guid.NewGuid(),
            NewTenantId(),
            TestContext.Current.CancellationToken);

        Assert.False(deleted);
    }

    private static string NewTenantId() => $"tenant-budget-{Guid.NewGuid():N}";

    private IBudgetStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
