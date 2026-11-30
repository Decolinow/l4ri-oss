using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IGenerationUsageStore"/> adapter must satisfy.
/// Each test uses a fresh random tenant id, so adapters that share infrastructure
/// across tests stay isolated.
/// </summary>
public abstract class GenerationUsageStoreContractTests : IAsyncLifetime
{
    private IGenerationUsageStore? _store;

    protected abstract Task<IGenerationUsageStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task RecordAsync_WithoutTimestamp_StoresTheCurrentTime()
    {
        var store = RequireStore();
        var tenant = NewTenantId();

        await store.RecordAsync(
            new GenerationUsageRecord(Guid.NewGuid(), tenant, new GenerationUsageLineItem("image", "p", 1, 2m, 2m)),
            TestContext.Current.CancellationToken);

        var rows = await store.ListAsync(
            tenant,
            since: DateTimeOffset.UtcNow.AddMinutes(-1),
            cancellationToken: TestContext.Current.CancellationToken);

        var row = Assert.Single(rows);
        Assert.NotEqual(default, row.Timestamp);
    }

    [Fact]
    public async Task ListAsync_SinceAndUntil_FilterByTheStoredTimestamp()
    {
        var store = RequireStore();
        var tenant = NewTenantId();
        var first = DateTimeOffset.UtcNow.AddDays(-2);
        var second = first.AddHours(1);

        await store.RecordAsync(
            new GenerationUsageRecord(Guid.NewGuid(), tenant, new GenerationUsageLineItem("image", "p", 1, 1m, 1m), Timestamp: first),
            TestContext.Current.CancellationToken);
        await store.RecordAsync(
            new GenerationUsageRecord(Guid.NewGuid(), tenant, new GenerationUsageLineItem("image", "p", 1, 2m, 2m), Timestamp: second),
            TestContext.Current.CancellationToken);

        var rows = await store.ListAsync(
            tenant,
            since: first.AddMinutes(-5),
            until: first.AddMinutes(5),
            cancellationToken: TestContext.Current.CancellationToken);

        var row = Assert.Single(rows);
        Assert.Equal(1m, row.LineItem.TotalCost);
    }

    [Fact]
    public async Task SumAsync_WithMoreRowsThanTheListLimit_CountsEveryRow()
    {
        var store = RequireStore();
        var tenant = NewTenantId();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        for (var i = 0; i < 5_010; i++)
        {
            await store.RecordAsync(
                new GenerationUsageRecord(
                    Guid.NewGuid(), tenant, new GenerationUsageLineItem("image", "p", 1, 1m, 1m),
                    UserId: "u1", Timestamp: at, AgentId: "a1"),
                TestContext.Current.CancellationToken);
        }

        var totals = await store.SumAsync(
            tenant, since: at.AddMinutes(-1), cancellationToken: TestContext.Current.CancellationToken);

        var total = Assert.Single(totals);
        Assert.Equal(5010m, total.TotalCost);
    }

    [Fact]
    public async Task SumAsync_GroupsByUserAgentAndCurrency()
    {
        var store = RequireStore();
        var tenant = NewTenantId();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        await RecordAsync(store, tenant, at, "u1", "a1", "USD", 1m);
        await RecordAsync(store, tenant, at, "u1", "a1", "USD", 2m);
        await RecordAsync(store, tenant, at, "u1", "a2", "USD", 4m);
        await RecordAsync(store, tenant, at, "u2", "a1", "USD", 8m);
        await RecordAsync(store, tenant, at, "u1", "a1", "EUR", 16m);
        await RecordAsync(store, tenant, at, null, null, "USD", 32m);

        var totals = await store.SumAsync(tenant, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(5, totals.Count);
        Assert.Equal(3m, totals.Single(t => t.UserId == "u1" && t.AgentId == "a1" && t.Currency == "USD").TotalCost);
        Assert.Equal(4m, totals.Single(t => t.UserId == "u1" && t.AgentId == "a2" && t.Currency == "USD").TotalCost);
        Assert.Equal(8m, totals.Single(t => t.UserId == "u2" && t.AgentId == "a1" && t.Currency == "USD").TotalCost);
        Assert.Equal(16m, totals.Single(t => t.UserId == "u1" && t.AgentId == "a1" && t.Currency == "EUR").TotalCost);
        Assert.Equal(32m, totals.Single(t => t.UserId is null && t.AgentId is null && t.Currency == "USD").TotalCost);
    }

    [Fact]
    public async Task SumAsync_IgnoresRowsOutsideTheWindowAndOtherTenants()
    {
        var store = RequireStore();
        var tenant = NewTenantId();
        var at = DateTimeOffset.UtcNow.AddHours(-3);
        await RecordAsync(store, tenant, at, "u1", "a1", "USD", 1m);
        await RecordAsync(store, tenant, at.AddHours(-2), "u1", "a1", "USD", 10m);
        await RecordAsync(store, tenant, at.AddHours(2), "u1", "a1", "USD", 100m);
        await RecordAsync(store, NewTenantId(), at, "u1", "a1", "USD", 1000m);

        var totals = await store.SumAsync(
            tenant, since: at.AddMinutes(-30), until: at.AddMinutes(30),
            cancellationToken: TestContext.Current.CancellationToken);

        var total = Assert.Single(totals);
        Assert.Equal(1m, total.TotalCost);
    }

    [Fact]
    public async Task RecordAsync_WithTheSameIdempotencyKeyTwice_StoresOneRow()
    {
        var store = RequireStore();
        var tenant = NewTenantId();
        var first = Guid.NewGuid();

        await RecordWithKeyAsync(store, tenant, "key-1", first, 1m);
        await RecordWithKeyAsync(store, tenant, "key-1", Guid.NewGuid(), 2m);

        var rows = await store.ListAsync(tenant, cancellationToken: TestContext.Current.CancellationToken);
        var row = Assert.Single(rows);
        Assert.Equal(first, row.Id);
        Assert.Equal(1m, row.LineItem.TotalCost);
        var totals = await store.SumAsync(tenant, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1m, Assert.Single(totals).TotalCost);
    }

    [Fact]
    public async Task RecordAsync_SameKeyInAnotherTenant_StoresBoth()
    {
        var store = RequireStore();
        var tenantA = NewTenantId();
        var tenantB = NewTenantId();

        await RecordWithKeyAsync(store, tenantA, "key-1", Guid.NewGuid(), 1m);
        await RecordWithKeyAsync(store, tenantB, "key-1", Guid.NewGuid(), 1m);

        Assert.Single(await store.ListAsync(tenantA, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await store.ListAsync(tenantB, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RecordAsync_WithoutAKey_StoresEveryRow()
    {
        var store = RequireStore();
        var tenant = NewTenantId();

        await RecordWithKeyAsync(store, tenant, null, Guid.NewGuid(), 1m);
        await RecordWithKeyAsync(store, tenant, null, Guid.NewGuid(), 1m);
        await RecordWithKeyAsync(store, tenant, " ", Guid.NewGuid(), 1m);
        await RecordWithKeyAsync(store, tenant, " ", Guid.NewGuid(), 1m);

        var rows = await store.ListAsync(tenant, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(4, rows.Count);
    }

    [Fact]
    public async Task RecordAsync_RoundTripsModelRunAndFractionalUnits()
    {
        var store = RequireStore();
        var tenant = NewTenantId();

        await store.RecordAsync(
            new GenerationUsageRecord(
                Guid.NewGuid(), tenant, new GenerationUsageLineItem("video", "p", 0.7m, 10m, 7m),
                ModelId: "m1", RunId: "r1", IdempotencyKey: "key-rt"),
            TestContext.Current.CancellationToken);

        var row = Assert.Single(await store.ListAsync(tenant, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0.7m, row.LineItem.Units);
        Assert.Equal("m1", row.ModelId);
        Assert.Equal("r1", row.RunId);
        Assert.Equal("key-rt", row.IdempotencyKey);
    }

    private static ValueTask RecordWithKeyAsync(
        IGenerationUsageStore store, string tenant, string? key, Guid id, decimal cost)
        => store.RecordAsync(
            new GenerationUsageRecord(
                id, tenant, new GenerationUsageLineItem("image", "p", 1, cost, cost), IdempotencyKey: key),
            TestContext.Current.CancellationToken);

    [Fact]
    public async Task RecordAsync_AnUnpricedRow_KeepsItsUnknownCostAndReason_AndIsCountedByNoSum()
    {
        var store = RequireStore();
        var tenant = NewTenantId();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var unpriced = GenerationUsageRecord.ForUnpriced(
            Guid.NewGuid(), tenant, "image", "fal", "mystery", "No price is known for the model.", "u1", "s1", at, "a1", "r1", "k1#unpriced");
        var priced = new GenerationUsageRecord(Guid.NewGuid(), tenant, new GenerationUsageLineItem("image:per_image", "fal", 1, 0.5m, 0.5m), "u1", Timestamp: at, AgentId: "a1");
        await store.RecordAsync(unpriced, TestContext.Current.CancellationToken);
        await store.RecordAsync(priced, TestContext.Current.CancellationToken);
        // A retry of the same call writes nothing.
        await store.RecordAsync(unpriced with { Id = Guid.NewGuid() }, TestContext.Current.CancellationToken);

        var rows = await store.ListAsync(tenant, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, rows.Count);
        var read = Assert.Single(rows, row => row.Unpriced);
        Assert.Equal((unpriced.Id, "No price is known for the model.", "mystery", "image", "k1#unpriced"), (read.Id, read.UnpricedReason, read.ModelId, read.LineItem.Operation, read.IdempotencyKey));
        Assert.Null(read.Cost);
        Assert.Equal(0m, read.LineItem.TotalCost);
        Assert.Equal(0.5m, Assert.Single(rows, row => !row.Unpriced).Cost);
        var totals = await store.SumAsync(tenant, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0.5m, Assert.Single(totals).TotalCost);
    }

    private static ValueTask RecordAsync(
        IGenerationUsageStore store, string tenant, DateTimeOffset at, string? user, string? agent, string currency, decimal cost)
        => store.RecordAsync(
            new GenerationUsageRecord(
                Guid.NewGuid(), tenant, new GenerationUsageLineItem("image", "p", 1, cost, cost, currency),
                UserId: user, Timestamp: at, AgentId: agent),
            TestContext.Current.CancellationToken);

    private static string NewTenantId() => $"tenant-genusage-{Guid.NewGuid():N}";

    private IGenerationUsageStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
