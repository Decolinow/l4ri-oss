using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IMemoryRankingPolicyStore"/> adapter
/// must satisfy: tenant-scoped ranking policies with optional per-agent
/// overrides, tenant fallback for agents without an override, and a default
/// policy for tenants that never saved one. Each test uses a fresh random
/// tenant id so adapters that share infrastructure stay isolated. A durable
/// adapter is allowed not to write the default it returns for an unknown
/// tenant, so no test asserts that the default is persisted.
/// </summary>
public abstract class MemoryRankingPolicyStoreContractTests : IAsyncLifetime
{
    private IMemoryRankingPolicyStore? _store;

    protected abstract Task<IMemoryRankingPolicyStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task GetAsync_ForUnknownTenant_ReturnsTheDefaultPolicy()
    {
        var store = RequireStore();

        var policy = await store.GetAsync(
            NewTenantId(),
            agentId: null,
            TestContext.Current.CancellationToken);

        Assert.Null(policy.AgentId);
        Assert.Equal(MemoryRankingStrategyKind.ScoreMerge, policy.Strategy);
        Assert.Equal(5, policy.FinalTopK);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsTheTenantPolicy()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var policy = FullPolicy(tenantId, agentId: null);

        await store.UpsertAsync(policy, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(
            tenantId,
            agentId: null,
            TestContext.Current.CancellationToken);

        AssertSamePolicy(policy, loaded);
    }

    [Fact]
    public async Task UpsertAsync_ForAnAgent_IsReturnedForThatAgentOnly()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var agent = new AgentId(Guid.NewGuid());
        var otherAgent = new AgentId(Guid.NewGuid());
        var tenantPolicy = FullPolicy(tenantId, agentId: null) with { FinalTopK = 3 };
        var agentPolicy = FullPolicy(tenantId, agent) with { FinalTopK = 9 };
        await store.UpsertAsync(tenantPolicy, TestContext.Current.CancellationToken);
        await store.UpsertAsync(agentPolicy, TestContext.Current.CancellationToken);

        var forAgent = await store.GetAsync(
            tenantId,
            agent,
            TestContext.Current.CancellationToken);
        var forOtherAgent = await store.GetAsync(
            tenantId,
            otherAgent,
            TestContext.Current.CancellationToken);

        AssertSamePolicy(agentPolicy, forAgent);
        Assert.Null(forOtherAgent.AgentId);
        Assert.Equal(3, forOtherAgent.FinalTopK);
    }

    [Fact]
    public async Task GetAsync_ForAnAgentWithoutOverride_ReturnsTheTenantPolicy()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var tenantPolicy = FullPolicy(tenantId, agentId: null);
        await store.UpsertAsync(tenantPolicy, TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(
            tenantId,
            new AgentId(Guid.NewGuid()),
            TestContext.Current.CancellationToken);

        AssertSamePolicy(tenantPolicy, loaded);
    }

    [Fact]
    public async Task GetAsync_ForAnAgentWithoutOverrideOrTenantPolicy_ReturnsTheDefault()
    {
        var store = RequireStore();

        var loaded = await store.GetAsync(
            NewTenantId(),
            new AgentId(Guid.NewGuid()),
            TestContext.Current.CancellationToken);

        Assert.Null(loaded.AgentId);
        Assert.Equal(MemoryRankingStrategyKind.ScoreMerge, loaded.Strategy);
        Assert.Equal(5, loaded.FinalTopK);
    }

    [Fact]
    public async Task GetAsync_NeverReturnsAnotherTenantsPolicy()
    {
        var store = RequireStore();
        var tenantA = NewTenantId();
        var tenantB = NewTenantId();
        var agent = new AgentId(Guid.NewGuid());
        await store.UpsertAsync(
            FullPolicy(tenantA, agentId: null),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            FullPolicy(tenantA, agent),
            TestContext.Current.CancellationToken);

        var tenantPolicyOfB = await store.GetAsync(
            tenantB,
            agentId: null,
            TestContext.Current.CancellationToken);
        var agentPolicyOfB = await store.GetAsync(
            tenantB,
            agent,
            TestContext.Current.CancellationToken);

        Assert.Equal(MemoryRankingStrategyKind.ScoreMerge, tenantPolicyOfB.Strategy);
        Assert.Equal(5, tenantPolicyOfB.FinalTopK);
        Assert.Null(agentPolicyOfB.AgentId);
        Assert.Equal(MemoryRankingStrategyKind.ScoreMerge, agentPolicyOfB.Strategy);
        Assert.Equal(5, agentPolicyOfB.FinalTopK);
    }

    [Fact]
    public async Task TenantId_IsCaseInsensitiveAndTrimmed()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var agent = new AgentId(Guid.NewGuid());
        var tenantPolicy = FullPolicy(tenantId, agentId: null) with { FinalTopK = 4 };
        var agentPolicy = FullPolicy(tenantId, agent) with { FinalTopK = 8 };
        await store.UpsertAsync(tenantPolicy, TestContext.Current.CancellationToken);
        await store.UpsertAsync(agentPolicy, TestContext.Current.CancellationToken);
        var variant = $"  {tenantId.ToUpperInvariant()} ";

        var loadedTenant = await store.GetAsync(
            variant,
            agentId: null,
            TestContext.Current.CancellationToken);
        var loadedAgent = await store.GetAsync(
            variant,
            agent,
            TestContext.Current.CancellationToken);

        Assert.Equal(4, loadedTenant.FinalTopK);
        Assert.Equal(8, loadedAgent.FinalTopK);
        Assert.Equal(agent, loadedAgent.AgentId);
    }

    [Fact]
    public async Task UpsertAsync_ForTheSameKey_ReplacesThePreviousPolicy()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        await store.UpsertAsync(
            FullPolicy(tenantId, agentId: null) with { FinalTopK = 2 },
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            FullPolicy(tenantId, agentId: null) with
            {
                FinalTopK = 12,
                Strategy = MemoryRankingStrategyKind.GraphBoosted,
                TierWeights = null
            },
            TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(
            tenantId,
            agentId: null,
            TestContext.Current.CancellationToken);

        Assert.Equal(12, loaded.FinalTopK);
        Assert.Equal(MemoryRankingStrategyKind.GraphBoosted, loaded.Strategy);
        Assert.Null(loaded.TierWeights);
    }

    [Fact]
    public async Task DeleteAsync_ReturnsTheAgentToTheTenantPolicy()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var agent = new AgentId(Guid.NewGuid());
        await store.UpsertAsync(FullPolicy(tenantId, agentId: null) with { FinalTopK = 3 }, TestContext.Current.CancellationToken);
        await store.UpsertAsync(FullPolicy(tenantId, agent) with { FinalTopK = 9 }, TestContext.Current.CancellationToken);

        await store.DeleteAsync(tenantId, agent, TestContext.Current.CancellationToken);
        await store.DeleteAsync(tenantId, agent, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(tenantId, agent, TestContext.Current.CancellationToken);

        Assert.Null(loaded.AgentId);
        Assert.Equal(3, loaded.FinalTopK);
    }

    private static MemoryRankingPolicy FullPolicy(string tenantId, AgentId? agentId)
        => new(
            tenantId,
            agentId,
            MemoryRankingStrategyKind.WeightedFusion,
            TopKPerBackend: 31,
            FinalTopK: 6,
            MinScore: 0.35,
            RecencyHalfLifeHours: 48,
            ImportanceWeight: 0.4,
            EnableCrossEncoderRerank: true,
            RerankModelId: "rerank-model-1",
            AutoInjectIntoContext: true,
            AutoInjectTokenBudget: 750,
            UpdatedAt: new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero),
            UpdatedBy: "admin@example.test",
            TierWeights: new Dictionary<string, double>
            {
                ["FullText"] = 0.2,
                ["Vector"] = 0.5,
                ["Graph"] = 0.3
            },
            RrfK: 42,
            RerankCandidates: 17,
            AutoInjectUsePreviousMessage: false);

    private static void AssertSamePolicy(MemoryRankingPolicy expected, MemoryRankingPolicy actual)
    {
        Assert.Equal(expected.AgentId, actual.AgentId);
        Assert.Equal(expected.Strategy, actual.Strategy);
        Assert.Equal(expected.TopKPerBackend, actual.TopKPerBackend);
        Assert.Equal(expected.FinalTopK, actual.FinalTopK);
        Assert.Equal(expected.MinScore, actual.MinScore);
        Assert.Equal(expected.RecencyHalfLifeHours, actual.RecencyHalfLifeHours);
        Assert.Equal(expected.ImportanceWeight, actual.ImportanceWeight);
        Assert.Equal(expected.EnableCrossEncoderRerank, actual.EnableCrossEncoderRerank);
        Assert.Equal(expected.RerankModelId, actual.RerankModelId);
        Assert.Equal(expected.AutoInjectIntoContext, actual.AutoInjectIntoContext);
        Assert.Equal(expected.AutoInjectTokenBudget, actual.AutoInjectTokenBudget);
        Assert.Equal(expected.RrfK, actual.RrfK);
        Assert.Equal(expected.RerankCandidates, actual.RerankCandidates);
        Assert.Equal(expected.AutoInjectUsePreviousMessage, actual.AutoInjectUsePreviousMessage);
        Assert.Equal(expected.UpdatedAt, actual.UpdatedAt);
        Assert.Equal(expected.UpdatedBy, actual.UpdatedBy);
        Assert.NotNull(actual.TierWeights);
        Assert.Equal(
            expected.TierWeights!.OrderBy(pair => pair.Key),
            actual.TierWeights!.OrderBy(pair => pair.Key));
    }

    private static string NewTenantId() => $"tenant-ranking-policy-{Guid.NewGuid():N}";

    private IMemoryRankingPolicyStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
