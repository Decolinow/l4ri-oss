using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IMemoryPolicyStore"/> adapter must
/// satisfy: unset policies resolve to an enabled default, an agent-scoped
/// policy overrides the tenant policy only when one exists, and the
/// retention sweep's tenant-level listing never leaks agent-scoped entries.
/// See <see cref="RunCheckpointStoreContractTests"/> for the subclassing
/// pattern. Each test uses a fresh random tenant/agent id, so adapters that
/// share infrastructure across tests (e.g. a real Redis/Mongo instance) stay
/// isolated without needing per-test cleanup.
/// </summary>
public abstract class MemoryPolicyStoreContractTests : IAsyncLifetime
{
    private IMemoryPolicyStore? _store;

    protected abstract Task<IMemoryPolicyStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task GetAsync_WhenNoPolicyExists_ReturnsEnabledDefault()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();

        var policy = await store.GetAsync(tenantId, TestContext.Current.CancellationToken);

        Assert.True(policy.IsEnabled);
        Assert.Null(policy.RetentionPeriod);
        Assert.Null(policy.AgentId);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsTheTenantPolicy()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var policy = new MemoryGovernancePolicy(
            tenantId, AgentId: null, IsEnabled: false, TimeSpan.FromDays(30), DateTimeOffset.UtcNow, "admin-1");

        await store.UpsertAsync(policy, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(tenantId, TestContext.Current.CancellationToken);

        Assert.False(loaded.IsEnabled);
        Assert.Equal(TimeSpan.FromDays(30), loaded.RetentionPeriod);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsTheScopeOfAnAgentPolicy()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var agentId = AgentId.Create();

        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, agentId, IsEnabled: true, null, DateTimeOffset.UtcNow, "admin-1") { Scope = MemoryScope.Agent },
            TestContext.Current.CancellationToken);

        Assert.Equal(MemoryScope.Agent, (await store.GetAsync(tenantId, agentId, TestContext.Current.CancellationToken)).Scope);
        Assert.Equal(MemoryScope.Shared, (await store.GetAsync(tenantId, TestContext.Current.CancellationToken)).Scope);
    }

    [Fact]
    public async Task GetAsync_ByAgentId_WhenScopedPolicyMissing_FallsBackToTenantPolicy()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, AgentId: null, IsEnabled: false, null, DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);

        var resolved = await store.GetAsync(tenantId, AgentId.Create(), TestContext.Current.CancellationToken);

        Assert.False(resolved.IsEnabled);
        Assert.Null(resolved.AgentId);
    }

    [Fact]
    public async Task GetAsync_ByAgentId_WhenScopedPolicyExists_OverridesTenantPolicy()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var scopedAgentId = AgentId.Create();
        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, AgentId: null, IsEnabled: false, null, DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, scopedAgentId, IsEnabled: true, TimeSpan.FromDays(7), DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);

        var resolved = await store.GetAsync(tenantId, scopedAgentId, TestContext.Current.CancellationToken);

        Assert.True(resolved.IsEnabled);
        Assert.Equal(scopedAgentId, resolved.AgentId);
    }

    [Fact]
    public async Task ListWithRetentionAsync_IncludesTenantWideAndAgentScopedPoliciesWithRetentionConfigured()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var agentId = AgentId.Create();
        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, AgentId: null, IsEnabled: true, TimeSpan.FromDays(14), DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, agentId, IsEnabled: true, TimeSpan.FromDays(3), DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, AgentId.Create(), IsEnabled: true, RetentionPeriod: null, DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);

        var withRetention = (await store.ListWithRetentionAsync(TestContext.Current.CancellationToken))
            .Where(policy => policy.TenantId == tenantId)
            .ToArray();

        Assert.Equal(2, withRetention.Length);
        var tenantMatch = Assert.Single(withRetention, policy => policy.AgentId is null);
        Assert.Equal(TimeSpan.FromDays(14), tenantMatch.RetentionPeriod);
        var agentMatch = Assert.Single(withRetention, policy => policy.AgentId is not null);
        Assert.Equal(agentId, agentMatch.AgentId);
        Assert.Equal(TimeSpan.FromDays(3), agentMatch.RetentionPeriod);
    }

    [Fact]
    public async Task ListWithRetentionAsync_KeepsAnAgentPolicyOfOneTenantOutOfAnotherTenant()
    {
        var store = RequireStore();
        var tenantA = NewTenantId();
        var tenantB = NewTenantId();
        var agentId = AgentId.Create();
        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantA, agentId, IsEnabled: true, TimeSpan.FromDays(3), DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);

        var forB = await store.GetAsync(tenantB, agentId, TestContext.Current.CancellationToken);
        var listed = await store.ListWithRetentionAsync(TestContext.Current.CancellationToken);

        Assert.Null(forB.RetentionPeriod);
        Assert.DoesNotContain(listed, policy => policy.TenantId == tenantB);
    }

    [Fact]
    public async Task ListWithRetentionAsync_ExcludesTenantPoliciesWithoutRetentionConfigured()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, AgentId: null, IsEnabled: true, RetentionPeriod: null, DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);

        var withRetention = await store.ListWithRetentionAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(withRetention, policy => policy.TenantId == tenantId);
    }

    [Fact]
    public async Task GetAsync_WhenNoPolicyExists_HasNoGraphExtractionChoice()
    {
        var store = RequireStore();

        var policy = await store.GetAsync(NewTenantId(), TestContext.Current.CancellationToken);

        Assert.Null(policy.GraphExtraction);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsTheGraphExtractionChoicesOfTheTenant()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var graph = new MemoryGraphExtractionPolicy(
            Enabled: MemoryGraphExtractionSwitch.On,
            Provider: "anthropic",
            Model: "claude-small",
            VerificationProvider: "google",
            VerificationModel: "gemini-check",
            VerificationMode: MemoryGraphVerificationMode.All,
            MinConfidence: 0.75);

        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, AgentId: null, IsEnabled: true, TimeSpan.FromDays(10), DateTimeOffset.UtcNow, "admin-1", graph),
            TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(tenantId, TestContext.Current.CancellationToken);

        Assert.Equal(graph, loaded.GraphExtraction);
        Assert.Equal(TimeSpan.FromDays(10), loaded.RetentionPeriod);
    }

    [Fact]
    public async Task UpsertAsync_WithoutGraphExtraction_ClearsAnEarlierChoice()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        await store.UpsertAsync(
            new MemoryGovernancePolicy(
                tenantId, null, true, null, DateTimeOffset.UtcNow, "admin-1",
                new MemoryGraphExtractionPolicy(Enabled: MemoryGraphExtractionSwitch.Off, Provider: "openai")),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, null, true, null, DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(tenantId, TestContext.Current.CancellationToken);

        Assert.Null(loaded.GraphExtraction);
    }

    [Fact]
    public async Task GraphExtraction_OfOneTenant_IsNeverSeenByAnotherTenant()
    {
        var store = RequireStore();
        var tenantA = NewTenantId();
        var tenantB = NewTenantId();
        await store.UpsertAsync(
            new MemoryGovernancePolicy(
                tenantA, null, true, null, DateTimeOffset.UtcNow, "admin-1",
                new MemoryGraphExtractionPolicy(Provider: "anthropic", Model: "claude-small")),
            TestContext.Current.CancellationToken);

        var forB = await store.GetAsync(tenantB, TestContext.Current.CancellationToken);

        Assert.Null(forB.GraphExtraction);
    }

    [Fact]
    public async Task ListWithRetentionAsync_KeepsTheGraphExtractionChoices()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var graph = new MemoryGraphExtractionPolicy(Model: "m", Provider: "openai");
        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, null, true, TimeSpan.FromDays(5), DateTimeOffset.UtcNow, "admin-1", graph),
            TestContext.Current.CancellationToken);

        var listed = (await store.ListWithRetentionAsync(TestContext.Current.CancellationToken))
            .Single(policy => policy.TenantId == tenantId);

        Assert.Equal(graph, listed.GraphExtraction);
    }

    [Fact]
    public async Task GetAsync_WhenNoPolicyExists_HasNoEmbeddingChoice()
    {
        var store = RequireStore();

        var policy = await store.GetAsync(NewTenantId(), TestContext.Current.CancellationToken);

        Assert.Null(policy.Embedding);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsTheEmbeddingChoiceOfTheTenant()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var embedding = new MemoryEmbeddingPolicy(Module: "openai", Model: "text-embedding-3-small", Dimensions: 1536);

        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, null, true, null, DateTimeOffset.UtcNow, "admin-1", Embedding: embedding),
            TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(tenantId, TestContext.Current.CancellationToken);
        var listed = await store.ListWithRetentionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(embedding, loaded.Embedding);
        Assert.DoesNotContain(listed, policy => policy.TenantId == tenantId && policy.Embedding is not null && policy.Embedding != embedding);
    }

    [Fact]
    public async Task UpsertAsync_WithoutEmbedding_ClearsAnEarlierChoice_AndOtherTenantsNeverSeeIt()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var other = NewTenantId();
        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, null, true, null, DateTimeOffset.UtcNow, "admin-1", Embedding: new MemoryEmbeddingPolicy(Dimensions: 768)),
            TestContext.Current.CancellationToken);
        Assert.Null((await store.GetAsync(other, TestContext.Current.CancellationToken)).Embedding);

        await store.UpsertAsync(
            new MemoryGovernancePolicy(tenantId, null, true, null, DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);

        Assert.Null((await store.GetAsync(tenantId, TestContext.Current.CancellationToken)).Embedding);
    }

    private static string NewTenantId() => $"tenant-contract-{Guid.NewGuid():N}";

    private IMemoryPolicyStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
