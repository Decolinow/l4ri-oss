using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IRagPolicyStore"/> adapter must
/// satisfy: tenant-scoped read/write/delete and isolation. See
/// <see cref="MemoryPolicyStoreContractTests"/> for the subclassing pattern.
/// Each test uses a fresh random tenant id, so adapters that share
/// infrastructure across tests stay isolated.
/// </summary>
public abstract class RagPolicyStoreContractTests : IAsyncLifetime
{
    private IRagPolicyStore? _store;

    protected abstract Task<IRagPolicyStore?> CreateStoreAsync();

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
        var policy = RagPolicy.CreateDefault(
            tenantId,
            "Strict retrieval",
            description: "Graph only, no query log")
            with
            {
                HybridSearch = HybridSearchConfig.CreateDefault() with { GraphEnabled = true },
                QueryLogEnabled = false
            };

        await store.UpsertAsync(policy, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(
            policy.Id,
            tenantId,
            TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal("Strict retrieval", loaded!.Name);
        Assert.False(loaded.QueryLogEnabled);
        Assert.True(loaded.HybridSearch.GraphEnabled);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsChunkingOptions()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var chunking = new ChunkingOptions
        {
            Strategy = ChunkingStrategyKind.SemanticSimilarity,
            MaxTokensPerChunk = 321,
            OverlapTokens = 17,
            SemanticBreakpointPercentile = 0
        };
        var withChunking = RagPolicy.CreateDefault(tenantId, "With chunking") with { Chunking = chunking };
        var withoutChunking = RagPolicy.CreateDefault(tenantId, "Without chunking");

        await store.UpsertAsync(withChunking, TestContext.Current.CancellationToken);
        await store.UpsertAsync(withoutChunking, TestContext.Current.CancellationToken);
        var loadedWith = await store.GetAsync(withChunking.Id, tenantId, TestContext.Current.CancellationToken);
        var loadedWithout = await store.GetAsync(withoutChunking.Id, tenantId, TestContext.Current.CancellationToken);

        Assert.Equal(chunking, loadedWith!.Chunking);
        Assert.Null(loadedWithout!.Chunking);
    }

    [Fact]
    public async Task ListAsync_ReturnsOnlyPoliciesForTheTenant()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var otherTenantId = NewTenantId();
        await store.UpsertAsync(
            RagPolicy.CreateDefault(tenantId, "A"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            RagPolicy.CreateDefault(otherTenantId, "B"),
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
        var policy = RagPolicy.CreateDefault(tenantId, "A");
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
        var policy = RagPolicy.CreateDefault(tenantId, "A");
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
    public async Task ListAsync_ReturnsTenantPoliciesOrderedByName()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        await store.UpsertAsync(
            RagPolicy.CreateDefault(tenantId, "charlie"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            RagPolicy.CreateDefault(tenantId, "alpha"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            RagPolicy.CreateDefault(tenantId, "bravo"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            RagPolicy.CreateDefault(NewTenantId(), "aaa-other"),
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
        var policy = RagPolicy.CreateDefault(tenantId, "A");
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
    public async Task TenantId_IsCaseInsensitiveAndTrimmed_ForGetListAndDelete()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var policy = RagPolicy.CreateDefault(tenantId, "A");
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
        var policy = RagPolicy.CreateDefault(tenantId, "First");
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
            RagPolicy.CreateDefault(tenantA, "A") with { Id = id },
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            RagPolicy.CreateDefault(tenantB, "B") with { Id = id },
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
                RagPolicy.CreateDefault(string.Empty, "A"),
                TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await store.UpsertAsync(
                RagPolicy.CreateDefault(NewTenantId(), " "),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertAsync_PolicyWithoutAFloor_LoadsWithoutAFloor()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var policy = RagPolicy.CreateDefault(tenantId, "No floor");
        await store.UpsertAsync(policy, TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(policy.Id, tenantId, TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Null(loaded!.HybridSearch.MinScore);
    }

    [Fact]
    public async Task UpsertAsync_RoundTripsChunkingAndHybridSearchConfig()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var policy = RagPolicy.CreateDefault(tenantId, "Full") with
        {
            HybridSearch = HybridSearchConfig.CreateDefault() with
            {
                KeywordEnabled = true,
                GraphEnabled = true,
                FusionType = FusionStrategyKind.WeightedLinear,
                MaxResults = 11,
                RerankerEnabled = true,
                RerankerKind = RerankerKind.ChatModel,
                RerankModelId = "rerank-model",
                HyDEEnabled = true,
                HyDECount = 4,
                GraphTimeoutMilliseconds = 2500,
                MinScore = 0.0125
            },
            Chunking = new ChunkingOptions
            {
                Strategy = ChunkingStrategyKind.SemanticSimilarity,
                MaxTokensPerChunk = 321,
                OverlapTokens = 12,
                SemanticBreakpointPercentile = 0.9
            }
        };
        await store.UpsertAsync(policy, TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(
            policy.Id,
            tenantId,
            TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(policy.HybridSearch, loaded!.HybridSearch);
        Assert.Equal(policy.Chunking, loaded.Chunking);
    }

    private static string NewTenantId() => $"tenant-rag-policy-{Guid.NewGuid():N}";

    private IRagPolicyStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
