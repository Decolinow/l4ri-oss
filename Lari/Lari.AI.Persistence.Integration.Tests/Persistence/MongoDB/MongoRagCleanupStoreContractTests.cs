using Lari.AI.ContractTests.Retrieval;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.MongoDB.Rag;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="RagCleanupStoreContractTests"/> suite against a real MongoDB instance.</summary>
public sealed class MongoRagCleanupStoreContractTests : RagCleanupStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IRagCleanupStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_rag_cleanup"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoRagCleanupStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return store;
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }

    [Fact]
    public async Task Task_SurvivesANewStoreInstanceOverTheSameDatabase()
    {
        RequireStore();
        var tenant = NewTenant();
        var task = Track(NewTask(tenant) with
        {
            Kind = RagCleanupTaskKind.CollectionDelete,
            DocumentChunks = [new RagCleanupDocument(Guid.NewGuid(), ["a", "b"])]
        });
        await new MongoRagCleanupStore(_database!).EnqueueAsync(task, Ct);

        var restarted = new MongoRagCleanupStore(_database!);
        var loaded = Assert.Single(await restarted.ListAsync(tenant, 10, Ct));

        Assert.Equal(task.Id, loaded.Id);
        Assert.Equal(["a", "b"], Assert.Single(loaded.DocumentChunks).ChunkIds);
        Assert.True(await restarted.CompleteAsync(task.Id, tenant, Ct));
    }

    [Fact]
    public async Task Migration_CreatesTheTenantIndexes()
    {
        RequireStore();

        var indexes = await (await _database!.GetCollection<global::MongoDB.Bson.BsonDocument>("rag_cleanup_tasks")
            .Indexes.ListAsync(Ct)).ToListAsync(Ct);

        Assert.Contains(indexes, index => index["name"].AsString == "TenantId_1__id_1" && index.GetValue("unique", false).AsBoolean);
        Assert.Contains(indexes, index => index["name"].AsString == "TenantId_1_CreatedAt_1");
    }
}
