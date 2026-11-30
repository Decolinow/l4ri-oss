using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Persistence.MongoDB.Integrations;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Simulated restarts (a second store instance on the same database, with the
/// migration run again) for the MongoDB memory policy-template and
/// ranking-policy stores. Requires a reachable MongoDB; skipped otherwise.
/// </summary>
public sealed class MongoMemoryPolicyStoresRestartTests
{
    [Fact]
    public async Task UpsertedTemplate_SurvivesANewStoreInstance()
    {
        var database = await RequireDatabaseAsync();
        try
        {
            var tenantId = NewTenantId();
            var first = await CreateTemplateStoreAsync(database);
            var policy = MemoryPolicy.CreateDefault(tenantId, "Durable") with
            {
                Config = MemoryConfig.CreateDefault() with
                {
                    ActiveTiers = [MemoryTierKind.Vector, MemoryTierKind.Graph],
                    FinalTopK = 8
                }
            };
            await first.UpsertAsync(policy, TestContext.Current.CancellationToken);

            var second = await CreateTemplateStoreAsync(database);
            var loaded = await second.GetAsync(
                policy.Id,
                tenantId,
                TestContext.Current.CancellationToken);

            Assert.NotNull(loaded);
            Assert.Equal("Durable", loaded!.Name);
            Assert.Equal([MemoryTierKind.Vector, MemoryTierKind.Graph], loaded.Config.ActiveTiers);
            Assert.Equal(8, loaded.Config.FinalTopK);
            Assert.Equal(policy.Id, Assert.Single(
                await second.ListAsync(tenantId, TestContext.Current.CancellationToken)).Id);
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task RankingPolicies_SurviveANewStoreInstance()
    {
        var database = await RequireDatabaseAsync();
        try
        {
            var tenantId = NewTenantId();
            var agent = new AgentId(Guid.NewGuid());
            var first = await CreateRankingStoreAsync(database);
            await first.UpsertAsync(
                RankingPolicy(tenantId, agentId: null, finalTopK: 3),
                TestContext.Current.CancellationToken);
            await first.UpsertAsync(
                RankingPolicy(tenantId, agent, finalTopK: 9),
                TestContext.Current.CancellationToken);

            var second = await CreateRankingStoreAsync(database);
            var tenantPolicy = await second.GetAsync(
                tenantId,
                agentId: null,
                TestContext.Current.CancellationToken);
            var agentPolicy = await second.GetAsync(
                tenantId,
                agent,
                TestContext.Current.CancellationToken);

            Assert.Equal(3, tenantPolicy.FinalTopK);
            Assert.Null(tenantPolicy.AgentId);
            Assert.Equal(9, agentPolicy.FinalTopK);
            Assert.Equal(agent, agentPolicy.AgentId);
            Assert.Equal(0.7, agentPolicy.TierWeights!["Vector"]);
            Assert.Equal(0.3, agentPolicy.TierWeights["Graph"]);
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task CrossTenant_PolicyWithSameId_StaysIsolatedAfterRestart()
    {
        var database = await RequireDatabaseAsync();
        try
        {
            var tenantA = NewTenantId();
            var tenantB = NewTenantId();
            var id = Guid.NewGuid();
            var first = await CreateTemplateStoreAsync(database);
            await first.UpsertAsync(
                MemoryPolicy.CreateDefault(tenantA, "A") with { Id = id },
                TestContext.Current.CancellationToken);
            await first.UpsertAsync(
                MemoryPolicy.CreateDefault(tenantB, "B") with { Id = id },
                TestContext.Current.CancellationToken);

            var second = await CreateTemplateStoreAsync(database);

            Assert.Equal("A", (await second.GetAsync(id, tenantA, TestContext.Current.CancellationToken))!.Name);
            Assert.Equal("B", (await second.GetAsync(id, tenantB, TestContext.Current.CancellationToken))!.Name);
            Assert.True(await second.DeleteAsync(id, tenantA, TestContext.Current.CancellationToken));
            Assert.Null(await second.GetAsync(id, tenantA, TestContext.Current.CancellationToken));
            Assert.NotNull(await second.GetAsync(id, tenantB, TestContext.Current.CancellationToken));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task MigrateAsync_RunTwice_DoesNotThrowAndCreatesTheIndexes()
    {
        var database = await RequireDatabaseAsync();
        try
        {
            var templates = new MongoMemoryPolicyTemplateStore(database);
            var ranking = new MongoMemoryRankingPolicyStore(database);

            await templates.MigrateAsync(TestContext.Current.CancellationToken);
            await templates.MigrateAsync(TestContext.Current.CancellationToken);
            await ranking.MigrateAsync(TestContext.Current.CancellationToken);
            await ranking.MigrateAsync(TestContext.Current.CancellationToken);

            var templateIndexes = await ListIndexesAsync(database, "memory_policy_templates");
            var rankingIndexes = await ListIndexesAsync(database, "memory_ranking_policies");
            Assert.Contains(templateIndexes, index => index["name"] == "tenant_name");
            Assert.Contains(
                rankingIndexes,
                index => index["name"] == "tenant_agent"
                    && index.Contains("unique")
                    && index["unique"].AsBoolean);
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, TestContext.Current.CancellationToken);
        }
    }

    private static MemoryRankingPolicy RankingPolicy(string tenantId, AgentId? agentId, int finalTopK)
        => MemoryRankingPolicy.CreateDefault(tenantId) with
        {
            AgentId = agentId,
            FinalTopK = finalTopK,
            Strategy = MemoryRankingStrategyKind.WeightedFusion,
            TierWeights = new Dictionary<string, double> { ["Vector"] = 0.7, ["Graph"] = 0.3 }
        };

    private static async Task<IMongoDatabase> RequireDatabaseAsync()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_mem_policy_restart"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        return database;
    }

    private static async Task<MongoMemoryPolicyTemplateStore> CreateTemplateStoreAsync(IMongoDatabase database)
    {
        var store = new MongoMemoryPolicyTemplateStore(database);
        await store.MigrateAsync(TestContext.Current.CancellationToken);
        return store;
    }

    private static async Task<MongoMemoryRankingPolicyStore> CreateRankingStoreAsync(IMongoDatabase database)
    {
        var store = new MongoMemoryRankingPolicyStore(database);
        await store.MigrateAsync(TestContext.Current.CancellationToken);
        return store;
    }

    private static async Task<List<global::MongoDB.Bson.BsonDocument>> ListIndexesAsync(
        IMongoDatabase database,
        string collectionName)
    {
        var cursor = await database
            .GetCollection<global::MongoDB.Bson.BsonDocument>(collectionName)
            .Indexes.ListAsync(TestContext.Current.CancellationToken);
        return await cursor.ToListAsync(TestContext.Current.CancellationToken);
    }

    private static string NewTenantId() => $"tenant-policy-restart-{Guid.NewGuid():N}";
}
