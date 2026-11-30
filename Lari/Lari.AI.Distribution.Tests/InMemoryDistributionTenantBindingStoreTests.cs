using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Distribution.Tests;

public sealed class InMemoryDistributionTenantBindingStoreTests
{
    [Fact]
    public async Task GetAsync_returns_null_when_no_binding_exists()
    {
        var store = new InMemoryDistributionTenantBindingStore();

        var result = await store.GetAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task UpsertAsync_then_GetAsync_round_trips()
    {
        var store = new InMemoryDistributionTenantBindingStore();
        var binding = new DistributionTenantBinding(
            "tenant-a", "retrieval", "cluster-a", DateTimeOffset.UtcNow, "admin");

        await store.UpsertAsync(binding, TestContext.Current.CancellationToken);
        var result = await store.GetAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal(binding, result);
    }

    [Fact]
    public async Task Two_tenants_can_be_bound_to_different_targets_independently()
    {
        var store = new InMemoryDistributionTenantBindingStore();
        await store.UpsertAsync(
            new DistributionTenantBinding("tenant-a", "retrieval", "cluster-a", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new DistributionTenantBinding("tenant-b", "retrieval", "cluster-b", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);

        var boundA = await store.GetAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);
        var boundB = await store.GetAsync("tenant-b", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("cluster-a", boundA!.TargetName);
        Assert.Equal("cluster-b", boundB!.TargetName);
    }

    [Fact]
    public async Task Two_tenants_can_be_bound_to_the_same_target()
    {
        var store = new InMemoryDistributionTenantBindingStore();
        await store.UpsertAsync(
            new DistributionTenantBinding("tenant-a", "retrieval", "cluster-a", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new DistributionTenantBinding("tenant-b", "retrieval", "cluster-a", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);

        var bound = await store.ListByTargetAsync("cluster-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal(2, bound.Count);
        Assert.Contains(bound, b => b.TenantId == "tenant-a");
        Assert.Contains(bound, b => b.TenantId == "tenant-b");
    }

    [Fact]
    public async Task UpsertAsync_overwrites_an_existing_binding_for_the_same_tenant_and_capability()
    {
        var store = new InMemoryDistributionTenantBindingStore();
        await store.UpsertAsync(
            new DistributionTenantBinding("tenant-a", "retrieval", "cluster-a", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new DistributionTenantBinding("tenant-a", "retrieval", "cluster-b", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);

        var result = await store.GetAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("cluster-b", result!.TargetName);
    }
}
