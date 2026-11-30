using Lari.AI.ContractTests.Retrieval;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.MongoDB.Rag;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="RagCatalogStoreContractTests"/> suite against a real MongoDB instance.</summary>
public sealed class MongoRagCatalogStoreContractTests : RagCatalogStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IRagCatalogStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_rag_catalog"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoRagCatalogStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return store;
    }

    [Fact]
    public async Task LegacyRow_WithoutTheIngestionStateFields_ReadsWithDefaults()
    {
        Assert.SkipWhen(_database is null, "MongoDB is not available.");
        var tenant = $"tenant-{Guid.NewGuid():N}";
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var legacy = new RagDocumentRecord(
            id, tenant, Guid.NewGuid(), "Legacy", string.Empty, [], 3, "legacy.txt", "text/plain", "content",
            RagDocumentStatus.Processing, [], null, now, now).ToBsonDocument();
        foreach (var field in new[]
                 {
                     "ClaimedBy", "ClaimExpiresAt", "Attempt", "NextAttemptAt", "ChunksTotal", "ChunksDone", "IndexingOptions"
                 })
        {
            Assert.True(legacy.Contains(field), $"{field} is not a stored field.");
            legacy.Remove(field);
        }

        await _database!.GetCollection<BsonDocument>("rag_documents").InsertOneAsync(
            legacy, cancellationToken: TestContext.Current.CancellationToken);

        var loaded = await new MongoRagCatalogStore(_database).GetDocumentAsync(
            id, tenant, TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(RagDocumentStatus.Processing, loaded.Status);
        Assert.Null(loaded.ClaimedBy);
        Assert.Equal(0, loaded.Attempt);
        Assert.Null(loaded.IndexingOptions);
        Assert.NotNull(await new MongoRagCatalogStore(_database).TryClaimDocumentAsync(
            id, tenant, "worker-1", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Migration_CreatesTheStatusIndex()
    {
        Assert.SkipWhen(_database is null, "MongoDB is not available.");

        var indexes = await (await _database!.GetCollection<BsonDocument>("rag_documents")
            .Indexes.ListAsync(TestContext.Current.CancellationToken)).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(indexes, index => index["name"].AsString == "TenantId_1_Status_1_UpdatedAt_1");
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}
