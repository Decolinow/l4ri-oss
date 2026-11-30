using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>The policy stores are tenant scoped: same id under two tenants stays apart, tenant ids are trimmed and case-insensitive.</summary>
public sealed class PolicyStoreTenantIsolationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RagPolicies_AreInvisibleToOtherTenantsAndTheTenantIdIsTrimmedAndCaseInsensitive()
    {
        var store = new InMemoryRagPolicyStore();
        var policy = RagPolicy.CreateDefault("  Tenant-A ", "policy");
        await store.UpsertAsync(policy, Ct);

        Assert.NotNull(await store.GetAsync(policy.Id, "tenant-a", Ct));
        Assert.Single(await store.ListAsync("TENANT-A", Ct));
        Assert.Null(await store.GetAsync(policy.Id, "tenant-b", Ct));
        Assert.Empty(await store.ListAsync("tenant-b", Ct));
        Assert.False(await store.DeleteAsync(policy.Id, "tenant-b", Ct));
        Assert.True(await store.DeleteAsync(policy.Id, "tenant-a", Ct));
    }

    [Fact]
    public async Task RagPolicies_TheSameIdUnderTwoTenantsKeepsTwoSeparatePolicies()
    {
        var store = new InMemoryRagPolicyStore();
        var id = Guid.CreateVersion7();
        await store.UpsertAsync(RagPolicy.CreateDefault("tenant-a", "a") with { Id = id, HybridSearch = new HybridSearchConfig { MaxResults = 2 } }, Ct);
        await store.UpsertAsync(RagPolicy.CreateDefault("tenant-b", "b") with { Id = id, HybridSearch = new HybridSearchConfig { MaxResults = 9 } }, Ct);

        Assert.Equal(2, (await store.GetAsync(id, "tenant-a", Ct))!.HybridSearch.MaxResults);
        Assert.Equal(9, (await store.GetAsync(id, "tenant-b", Ct))!.HybridSearch.MaxResults);
    }

    [Fact]
    public async Task MemoryPolicyTemplates_AreInvisibleToOtherTenantsAndTheTenantIdIsTrimmedAndCaseInsensitive()
    {
        var store = new InMemoryMemoryPolicyTemplateStore();
        var policy = new MemoryPolicy { Id = Guid.CreateVersion7(), TenantId = "  Tenant-A ", Name = "template" };
        await store.UpsertAsync(policy, Ct);

        Assert.NotNull(await store.GetAsync(policy.Id, "tenant-a", Ct));
        Assert.Single(await store.ListAsync("TENANT-A", Ct));
        Assert.Null(await store.GetAsync(policy.Id, "tenant-b", Ct));
        Assert.Empty(await store.ListAsync("tenant-b", Ct));
        Assert.False(await store.DeleteAsync(policy.Id, "tenant-b", Ct));
    }

    [Fact]
    public async Task MemoryPolicyTemplates_AreListedByName()
    {
        var store = new InMemoryMemoryPolicyTemplateStore();
        await store.UpsertAsync(new MemoryPolicy { Id = Guid.CreateVersion7(), TenantId = "tenant-a", Name = "b-second" }, Ct);
        await store.UpsertAsync(new MemoryPolicy { Id = Guid.CreateVersion7(), TenantId = "tenant-a", Name = "a-first" }, Ct);

        Assert.Equal(["a-first", "b-second"], (await store.ListAsync("tenant-a", Ct)).Select(policy => policy.Name));
    }
}
