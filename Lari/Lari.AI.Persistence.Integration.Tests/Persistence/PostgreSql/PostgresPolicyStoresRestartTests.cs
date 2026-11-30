using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Persistence.PostgreSql.Memory;
using Lari.AI.Persistence.PostgreSql.Retrieval;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Simulated restarts for the PostgreSQL policy stores: a second store
/// instance on the same <see cref="NpgsqlDataSource"/> (it re-runs the schema
/// batch) must read what the first one wrote, with all nested config intact.
/// </summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresPolicyStoresRestartTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is null)
        {
            return;
        }

        await PostgresStoreTables.DropAsync(_dataSource);
        await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task Template_SurvivesANewStoreInstance()
    {
        var dataSource = RequireDataSource();
        var tenantId = NewTenantId();
        var policy = MemoryPolicy.CreateDefault(tenantId, "Durable") with
        {
            Config = MemoryConfig.CreateDefault() with
            {
                ActiveTiers = [MemoryTierKind.Vector, MemoryTierKind.Graph],
                FinalTopK = 8
            }
        };
        await new PostgresMemoryPolicyTemplateStore(dataSource).UpsertAsync(policy, Ct);

        var second = new PostgresMemoryPolicyTemplateStore(dataSource);
        var loaded = await second.GetAsync(policy.Id, tenantId, Ct);

        Assert.NotNull(loaded);
        Assert.Equal("Durable", loaded!.Name);
        Assert.Equal([MemoryTierKind.Vector, MemoryTierKind.Graph], loaded.Config.ActiveTiers);
        Assert.Equal(8, loaded.Config.FinalTopK);
        Assert.Equal(policy.Id, Assert.Single(await second.ListAsync(tenantId, Ct)).Id);
    }

    [Fact]
    public async Task RankingPolicies_SurviveANewStoreInstance()
    {
        var dataSource = RequireDataSource();
        var tenantId = NewTenantId();
        var agent = new AgentId(Guid.NewGuid());
        var first = new PostgresMemoryRankingPolicyStore(dataSource);
        await first.UpsertAsync(RankingPolicy(tenantId, agentId: null, finalTopK: 3), Ct);
        await first.UpsertAsync(RankingPolicy(tenantId, agent, finalTopK: 9), Ct);

        var second = new PostgresMemoryRankingPolicyStore(dataSource);
        var tenantPolicy = await second.GetAsync(tenantId, agentId: null, Ct);
        var agentPolicy = await second.GetAsync(tenantId, agent, Ct);

        Assert.Equal(3, tenantPolicy.FinalTopK);
        Assert.Null(tenantPolicy.AgentId);
        Assert.Equal(9, agentPolicy.FinalTopK);
        Assert.Equal(agent, agentPolicy.AgentId);
        Assert.Equal(0.7, agentPolicy.TierWeights!["Vector"]);
        Assert.Equal(0.3, agentPolicy.TierWeights["Graph"]);
    }

    [Fact]
    public async Task RagPolicy_SurvivesANewStoreInstance()
    {
        var dataSource = RequireDataSource();
        var tenantId = NewTenantId();
        var policy = RagPolicy.CreateDefault(tenantId, "Durable", "Survives restarts") with
        {
            HybridSearch = HybridSearchConfig.CreateDefault() with
            {
                KeywordEnabled = true,
                GraphEnabled = true,
                FusionType = FusionStrategyKind.WeightedLinear,
                MaxResults = 9,
                RerankerEnabled = true,
                RerankerKind = RerankerKind.ChatModel
            },
            Chunking = new ChunkingOptions
            {
                Strategy = ChunkingStrategyKind.SemanticSimilarity,
                MaxTokensPerChunk = 300,
                OverlapTokens = 20
            },
            QueryLogEnabled = false
        };
        await new PostgresRagPolicyStore(dataSource).UpsertAsync(policy, Ct);

        var second = new PostgresRagPolicyStore(dataSource);
        var loaded = await second.GetAsync(policy.Id, tenantId, Ct);

        Assert.NotNull(loaded);
        Assert.Equal(policy.HybridSearch, loaded!.HybridSearch);
        Assert.Equal(policy.Chunking, loaded.Chunking);
        Assert.False(loaded.QueryLogEnabled);
        Assert.Equal("Survives restarts", loaded.Description);
    }

    [Fact]
    public async Task CrossTenant_SameId_StaysIsolated()
    {
        var dataSource = RequireDataSource();
        var tenantA = NewTenantId();
        var tenantB = NewTenantId();
        var id = Guid.NewGuid();
        var templates = new PostgresMemoryPolicyTemplateStore(dataSource);
        var rag = new PostgresRagPolicyStore(dataSource);
        await templates.UpsertAsync(MemoryPolicy.CreateDefault(tenantA, "A") with { Id = id }, Ct);
        await templates.UpsertAsync(MemoryPolicy.CreateDefault(tenantB, "B") with { Id = id }, Ct);
        await rag.UpsertAsync(RagPolicy.CreateDefault(tenantA, "A") with { Id = id }, Ct);
        await rag.UpsertAsync(RagPolicy.CreateDefault(tenantB, "B") with { Id = id }, Ct);

        var secondTemplates = new PostgresMemoryPolicyTemplateStore(dataSource);
        var secondRag = new PostgresRagPolicyStore(dataSource);

        Assert.Equal("A", (await secondTemplates.GetAsync(id, tenantA, Ct))!.Name);
        Assert.Equal("B", (await secondTemplates.GetAsync(id, tenantB, Ct))!.Name);
        Assert.Equal("A", (await secondRag.GetAsync(id, tenantA, Ct))!.Name);
        Assert.Equal("B", (await secondRag.GetAsync(id, tenantB, Ct))!.Name);
        Assert.True(await secondTemplates.DeleteAsync(id, tenantA, Ct));
        Assert.True(await secondRag.DeleteAsync(id, tenantA, Ct));
        Assert.Null(await secondTemplates.GetAsync(id, tenantA, Ct));
        Assert.NotNull(await secondTemplates.GetAsync(id, tenantB, Ct));
        Assert.Null(await secondRag.GetAsync(id, tenantA, Ct));
        Assert.NotNull(await secondRag.GetAsync(id, tenantB, Ct));
    }

    private static MemoryRankingPolicy RankingPolicy(string tenantId, AgentId? agentId, int finalTopK)
        => MemoryRankingPolicy.CreateDefault(tenantId) with
        {
            AgentId = agentId,
            FinalTopK = finalTopK,
            Strategy = MemoryRankingStrategyKind.WeightedFusion,
            TierWeights = new Dictionary<string, double> { ["Vector"] = 0.7, ["Graph"] = 0.3 }
        };

    private NpgsqlDataSource RequireDataSource()
    {
        if (_dataSource is null)
        {
            Assert.Skip($"PostgreSQL at {IntegrationInfrastructure.PostgresEndpointForDiagnostics} is not reachable.");
        }

        return _dataSource;
    }

    private static string NewTenantId() => $"tenant-policy-restart-{Guid.NewGuid():N}";
}
