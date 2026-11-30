using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Persistence.MongoDB.Rag;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Simulated restarts (a second store instance on the same database, with the
/// migration run again) for <see cref="MongoRagPolicyStore"/>. Requires a
/// reachable MongoDB; skipped otherwise.
/// </summary>
public sealed class MongoRagPolicyStoreRestartTests
{
    [Fact]
    public async Task UpsertedPolicy_SurvivesANewStoreInstance()
    {
        var database = await RequireDatabaseAsync();
        try
        {
            var tenantId = NewTenantId();
            var first = await CreateStoreAsync(database);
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
            await first.UpsertAsync(policy, TestContext.Current.CancellationToken);

            var second = await CreateStoreAsync(database);
            var loaded = await second.GetAsync(
                policy.Id,
                tenantId,
                TestContext.Current.CancellationToken);

            Assert.NotNull(loaded);
            Assert.Equal(policy.HybridSearch, loaded!.HybridSearch);
            Assert.Equal(policy.Chunking, loaded.Chunking);
            Assert.False(loaded.QueryLogEnabled);
            Assert.Equal("Survives restarts", loaded.Description);
            Assert.Equal(
                policy.Id,
                Assert.Single(await second.ListAsync(tenantId, TestContext.Current.CancellationToken)).Id);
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
            var first = await CreateStoreAsync(database);
            await first.UpsertAsync(
                RagPolicy.CreateDefault(tenantA, "A") with { Id = id },
                TestContext.Current.CancellationToken);
            await first.UpsertAsync(
                RagPolicy.CreateDefault(tenantB, "B") with { Id = id },
                TestContext.Current.CancellationToken);

            var second = await CreateStoreAsync(database);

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
    public async Task MigrateAsync_RunTwice_DoesNotThrowAndCreatesTheIndex()
    {
        var database = await RequireDatabaseAsync();
        try
        {
            var store = new MongoRagPolicyStore(database);

            await store.MigrateAsync(TestContext.Current.CancellationToken);
            await store.MigrateAsync(TestContext.Current.CancellationToken);

            var cursor = await database
                .GetCollection<global::MongoDB.Bson.BsonDocument>("rag_policies")
                .Indexes.ListAsync(TestContext.Current.CancellationToken);
            var indexes = await cursor.ToListAsync(TestContext.Current.CancellationToken);
            Assert.Contains(indexes, index => index["name"] == "tenant_name");
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, TestContext.Current.CancellationToken);
        }
    }

    private static async Task<IMongoDatabase> RequireDatabaseAsync()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_rag_policy_restart"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        return database;
    }

    private static async Task<MongoRagPolicyStore> CreateStoreAsync(IMongoDatabase database)
    {
        var store = new MongoRagPolicyStore(database);
        await store.MigrateAsync(TestContext.Current.CancellationToken);
        return store;
    }

    private static string NewTenantId() => $"tenant-rag-policy-restart-{Guid.NewGuid():N}";
}
