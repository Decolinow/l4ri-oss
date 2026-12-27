using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Persistence.MongoDB.Rag;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// verifies <see cref="RagCollectionRecord"/> — including
/// the new <c>EmbeddingModuleName</c>/<c>EmbeddingModel</c> fields — round-trips
/// through the Mongo catalog store (MongoDB serializes the record by value).
/// Requires a reachable MongoDB instance; skipped otherwise.
/// </summary>
public sealed class MongoRagCatalogStoreTests
{
    [Fact]
    public async Task Collection_WithPinnedEmbedding_RoundTripsThroughMongo()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_rag_catalog_test"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        var store = new MongoRagCatalogStore(database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                () => store.MigrateAsync(TestContext.Current.CancellationToken)))
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} became unavailable during migration.");
        }

        var collection = new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = "tenant-a",
            Name = "Policies",
            Description = string.Empty,
            VectorStoreName = "lari-tenant-a-policies",
            EmbeddingDimensions = 2,
            IsEnabled = true,
            HybridConfig = HybridSearchConfig.CreateDefault(),
            QueryLogEnabled = true,
            EmbeddingModuleName = "openrouter",
            EmbeddingModel = "openai/text-embedding-3-small"
        };

        await store.UpsertCollectionAsync(collection, cancellationToken: TestContext.Current.CancellationToken);

        var loaded = await store.GetCollectionAsync(
            collection.Id,
            "tenant-a",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal("openrouter", loaded!.EmbeddingModuleName);
        Assert.Equal("openai/text-embedding-3-small", loaded.EmbeddingModel);
        Assert.Equal(collection.VectorStoreName, loaded.VectorStoreName);

        var listed = await store.ListCollectionsAsync(
            "tenant-a",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(listed);
        Assert.Equal("openrouter", listed[0].EmbeddingModuleName);
    }

    [Fact]
    public async Task ADocumentAtTheDefaultContentLimit_IsStored()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_rag_catalog_limit"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;
        var store = new MongoRagCatalogStore(database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(ct)))
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} became unavailable during migration.");
        }

        // Three bytes per character in UTF-8, the largest a character of the basic plane takes.
        var content = new string('\u20AC', Lari.AI.Runtime.Retrieval.Application.RagIngestionOptions.DefaultMaxContentCharacters);
        var document = new RagDocumentRecord(
            Guid.CreateVersion7(), "tenant-a", Guid.CreateVersion7(), "Large", string.Empty, [], 3, "large.txt", "text/plain",
            content, RagDocumentStatus.Ready, [.. Enumerable.Range(0, 10_000).Select(index => $"{Guid.NewGuid():N}-{index}")],
            null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        await store.UpsertDocumentAsync(document, cancellationToken: ct);

        Assert.Equal(content.Length, (await store.GetDocumentAsync(document.Id, "tenant-a", cancellationToken: ct))!.Content.Length);
        await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, ct);
    }
}
