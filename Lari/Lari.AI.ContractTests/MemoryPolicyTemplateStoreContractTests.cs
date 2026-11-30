using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IMemoryPolicyTemplateStore"/> adapter
/// must satisfy: tenant-scoped read/write/delete and isolation for named memory
/// policy templates.
/// </summary>
public abstract class MemoryPolicyTemplateStoreContractTests : IAsyncLifetime
{
    private IMemoryPolicyTemplateStore? _store;

    protected abstract Task<IMemoryPolicyTemplateStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task GetAsync_WhenNoPolicyExists_ReturnsNull()
    {
        var store = RequireStore();

        var policy = await store.GetAsync(
            Guid.NewGuid(),
            NewTenantId(),
            TestContext.Current.CancellationToken);

        Assert.Null(policy);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsThePolicy()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var policy = MemoryPolicy.CreateDefault(
            tenantId,
            "Vector heavy")
            with
            {
                Config = MemoryConfig.CreateDefault() with
                {
                    ActiveTiers = [MemoryTierKind.FullText, MemoryTierKind.Vector],
                    AutoInjectIntoContext = true
                }
            };

        await store.UpsertAsync(policy, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(
            policy.Id,
            tenantId,
            TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal("Vector heavy", loaded!.Name);
        Assert.Equal(
            [MemoryTierKind.FullText, MemoryTierKind.Vector],
            loaded.Config.ActiveTiers);
        Assert.True(loaded.Config.AutoInjectIntoContext);
    }

    [Fact]
    public async Task ListAsync_ReturnsOnlyPoliciesForTheTenant()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        await store.UpsertAsync(
            MemoryPolicy.CreateDefault(tenantId, "A"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            MemoryPolicy.CreateDefault(NewTenantId(), "B"),
            TestContext.Current.CancellationToken);

        var listed = await store.ListAsync(
            tenantId,
            TestContext.Current.CancellationToken);

        var match = Assert.Single(listed, policy => policy.TenantId == tenantId);
        Assert.Equal("A", match.Name);
    }

    [Fact]
    public async Task GetAsync_ByOtherTenant_ReturnsNull()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var policy = MemoryPolicy.CreateDefault(tenantId, "A");
        await store.UpsertAsync(policy, TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(
            policy.Id,
            NewTenantId(),
            TestContext.Current.CancellationToken);

        Assert.Null(loaded);
    }

    [Fact]
    public async Task DeleteAsync_RemovesThePolicy()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var policy = MemoryPolicy.CreateDefault(tenantId, "A");
        await store.UpsertAsync(policy, TestContext.Current.CancellationToken);

        var deleted = await store.DeleteAsync(
            policy.Id,
            tenantId,
            TestContext.Current.CancellationToken);

        Assert.True(deleted);
        Assert.Null(await store.GetAsync(
            policy.Id,
            tenantId,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ListAsync_ReturnsTenantPoliciesOrderedByName()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        await store.UpsertAsync(
            MemoryPolicy.CreateDefault(tenantId, "charlie"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            MemoryPolicy.CreateDefault(tenantId, "alpha"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            MemoryPolicy.CreateDefault(tenantId, "bravo"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            MemoryPolicy.CreateDefault(NewTenantId(), "aaa-other"),
            TestContext.Current.CancellationToken);

        var listed = await store.ListAsync(
            tenantId,
            TestContext.Current.CancellationToken);

        Assert.Equal(["alpha", "bravo", "charlie"], listed.Select(policy => policy.Name));
    }

    [Fact]
    public async Task DeleteAsync_ByOtherTenant_ReturnsFalseAndKeepsThePolicy()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var policy = MemoryPolicy.CreateDefault(tenantId, "A");
        await store.UpsertAsync(policy, TestContext.Current.CancellationToken);

        var deleted = await store.DeleteAsync(
            policy.Id,
            NewTenantId(),
            TestContext.Current.CancellationToken);

        Assert.False(deleted);
        Assert.NotNull(await store.GetAsync(
            policy.Id,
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

    [Fact]
    public async Task TenantId_IsCaseInsensitiveAndTrimmed_ForGetListAndDelete()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var policy = MemoryPolicy.CreateDefault(tenantId, "A");
        await store.UpsertAsync(policy, TestContext.Current.CancellationToken);
        var variant = $"  {tenantId.ToUpperInvariant()} ";

        var loaded = await store.GetAsync(
            policy.Id,
            variant,
            TestContext.Current.CancellationToken);
        var listed = await store.ListAsync(
            variant,
            TestContext.Current.CancellationToken);
        var deleted = await store.DeleteAsync(
            policy.Id,
            variant,
            TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(policy.Id, Assert.Single(listed).Id);
        Assert.True(deleted);
        Assert.Null(await store.GetAsync(
            policy.Id,
            tenantId,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertAsync_WithTheSameId_ReplacesTheRecord()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var policy = MemoryPolicy.CreateDefault(tenantId, "First");
        await store.UpsertAsync(policy, TestContext.Current.CancellationToken);

        await store.UpsertAsync(
            policy with { Name = "Second", Description = "Updated" },
            TestContext.Current.CancellationToken);

        var listed = await store.ListAsync(
            tenantId,
            TestContext.Current.CancellationToken);
        var only = Assert.Single(listed);
        Assert.Equal("Second", only.Name);
        Assert.Equal("Updated", only.Description);
    }

    [Fact]
    public async Task UpsertAsync_WithTheSameIdUnderTwoTenants_KeepsTwoIndependentRecords()
    {
        var store = RequireStore();
        var tenantA = NewTenantId();
        var tenantB = NewTenantId();
        var id = Guid.NewGuid();
        await store.UpsertAsync(
            MemoryPolicy.CreateDefault(tenantA, "A") with { Id = id },
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            MemoryPolicy.CreateDefault(tenantB, "B") with { Id = id },
            TestContext.Current.CancellationToken);

        var a = await store.GetAsync(id, tenantA, TestContext.Current.CancellationToken);
        var b = await store.GetAsync(id, tenantB, TestContext.Current.CancellationToken);
        await store.DeleteAsync(id, tenantA, TestContext.Current.CancellationToken);

        Assert.Equal("A", a!.Name);
        Assert.Equal("B", b!.Name);
        Assert.Null(await store.GetAsync(id, tenantA, TestContext.Current.CancellationToken));
        Assert.NotNull(await store.GetAsync(id, tenantB, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertAsync_WithEmptyTenantOrName_ThrowsArgumentException()
    {
        var store = RequireStore();

        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await store.UpsertAsync(
                MemoryPolicy.CreateDefault(string.Empty, "A"),
                TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await store.UpsertAsync(
                MemoryPolicy.CreateDefault(NewTenantId(), " "),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertAsync_RoundTripsEveryConfigField()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var policy = MemoryPolicy.CreateDefault(tenantId, "Full") with
        {
            Config = MemoryConfig.CreateDefault() with
            {
                ActiveTiers = [MemoryTierKind.Graph, MemoryTierKind.FullText],
                Strategy = MemoryRankingStrategyKind.WeightedFusion,
                TopKPerBackend = 33,
                FinalTopK = 7,
                MinScore = 0.25,
                AutoInjectTokenBudget = 900,
                TierWeights = new Dictionary<string, double> { ["vector"] = 0.7, ["fulltext"] = 0.3 },
                RrfK = 42,
                RerankCandidates = 17,
                AutoInjectUsePreviousMessage = false,
                RerankModelId = "judge"
            }
        };
        await store.UpsertAsync(policy, TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(
            policy.Id,
            tenantId,
            TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(
            [MemoryTierKind.Graph, MemoryTierKind.FullText],
            loaded!.Config.ActiveTiers);
        Assert.Equal(MemoryRankingStrategyKind.WeightedFusion, loaded.Config.Strategy);
        Assert.Equal(33, loaded.Config.TopKPerBackend);
        Assert.Equal(7, loaded.Config.FinalTopK);
        Assert.Equal(0.25, loaded.Config.MinScore);
        Assert.Equal(900, loaded.Config.AutoInjectTokenBudget);
        Assert.Equal(0.7, loaded.Config.TierWeights!["vector"]);
        Assert.Equal(0.3, loaded.Config.TierWeights["fulltext"]);
        Assert.Equal(42, loaded.Config.RrfK);
        Assert.Equal(17, loaded.Config.RerankCandidates);
        Assert.False(loaded.Config.AutoInjectUsePreviousMessage);
        Assert.Equal("judge", loaded.Config.RerankModelId);
    }

    private static string NewTenantId() => $"tenant-memory-policy-{Guid.NewGuid():N}";

    private IMemoryPolicyTemplateStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
