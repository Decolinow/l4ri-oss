using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.VectorStorage.InMemory.Storage;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

/// <summary>The RAG screen's collection (the catalog) equals the source's collection, with the in-memory stores.</summary>
public sealed class RagStorageStatisticsSourceTests
{
    private sealed class SingleStoreResolver(IVectorStore store) : IVectorStoreResolver
    {
        public ValueTask<IVectorStore> ResolveAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(store);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StorageStatisticsContext Context(string tenant, bool tenantPart = true)
        => new(tenant, IncludeHost: !tenantPart, DateTimeOffset.UtcNow, new StatusThresholds(), IncludeTenant: tenantPart);

    private static RagDocumentRecord Document(Guid collection, string tenant, string title, params string[] chunkIds)
        => new(Guid.NewGuid(), tenant, collection, title, string.Empty, [], 1, title + ".md", "text/markdown", "body",
            RagDocumentStatus.Ready, chunkIds, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static async Task<(InMemoryRagCatalogStore Catalog, InMemoryVectorStore Vectors, RagCollectionRecord Collection)> SeedAsync(string tenant)
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new InMemoryVectorStore();
        var collection = new RagCollectionRecord { Id = Guid.NewGuid(), TenantId = tenant, Name = "Help center", VectorStoreName = $"{tenant}-help", EmbeddingDimensions = 3 };
        await catalog.UpsertCollectionAsync(collection, Ct);
        await vectors.CreateCollectionAsync(collection.VectorStoreName, 3, VectorDistance.Cosine, Ct);

        var first = Document(collection.Id, tenant, "first", "a-0", "a-1", "a-2");
        var second = Document(collection.Id, tenant, "second", "b-0", "b-1");
        await catalog.UpsertDocumentAsync(first, Ct);
        await catalog.UpsertDocumentAsync(second, Ct);
        await vectors.UpsertAsync(
            collection.VectorStoreName,
            first.ChunkIds.Concat(second.ChunkIds).Select(id => new VectorRecord(id, new float[] { 1, 0, 0 })),
            Ct);
        return (catalog, vectors, collection);
    }

    [Fact]
    public async Task TheCollectionOfTheScreenEqualsTheCollectionOfTheSource()
    {
        var (catalog, vectors, _) = await SeedAsync("t1");
        var source = new RagStorageStatisticsSource(new SingleStoreResolver(vectors), catalog);

        var card = await source.CollectAsync(Context("t1"), Ct);

        var row = Assert.Single(card.Tables.Single().Rows);
        Assert.Equal("Help center", row["collection"]);
        Assert.Equal(2L, row["documents"]);
        Assert.Equal(5L, row["chunks"]);
        Assert.Equal(5L, row["points"]);
        Assert.Equal(3, row["dimensions"]);
        Assert.Equal("matches", row["vectors"]);
        Assert.Equal(StatusSeverity.Ok, card.Severity);
        Assert.All(card.Totals, metric => Assert.Equal(StatusScope.Tenant, metric.Scope));
        Assert.Equal(5d, card.Totals.Single(metric => metric.Key == "points").Value);
    }

    [Fact]
    public async Task ACollectionWhosePointsDifferFromItsChunksIsFlagged()
    {
        var (catalog, vectors, collection) = await SeedAsync("t1");
        await vectors.DeleteAsync(collection.VectorStoreName, "a-0", Ct);
        var source = new RagStorageStatisticsSource(new SingleStoreResolver(vectors), catalog);

        var card = await source.CollectAsync(Context("t1"), Ct);

        Assert.Equal("differs", card.Tables.Single().Rows.Single()["vectors"]);
        Assert.Equal(StatusSeverity.Amber, card.Severity);
    }

    [Fact]
    public async Task ACollectionTheVectorStoreDoesNotKnowIsMissing()
    {
        var (catalog, _, _) = await SeedAsync("t1");
        var source = new RagStorageStatisticsSource(new SingleStoreResolver(new InMemoryVectorStore()), catalog);

        var card = await source.CollectAsync(Context("t1"), Ct);

        var row = card.Tables.Single().Rows.Single();
        Assert.Equal("missing", row["vectors"]);
        Assert.Null(row["points"]);
    }

    [Fact]
    public async Task AnotherTenantsCollectionsAreNotCounted()
    {
        var (catalog, vectors, _) = await SeedAsync("t1");
        var source = new RagStorageStatisticsSource(new SingleStoreResolver(vectors), catalog);

        var card = await source.CollectAsync(Context("t2"), Ct);

        Assert.Empty(card.Tables.Single().Rows);
        Assert.Equal(0d, card.Totals.Single(metric => metric.Key == "collections").Value);
    }

    [Fact]
    public async Task TheHostPartReadsNothingOfTheTenant()
    {
        var (catalog, vectors, _) = await SeedAsync("t1");
        var source = new RagStorageStatisticsSource(new SingleStoreResolver(vectors), catalog);

        var card = await source.CollectAsync(Context("t1", tenantPart: false), Ct);

        Assert.Empty(card.Totals);
        Assert.Empty(card.Tables);
    }

    [Fact]
    public async Task WithoutACatalogTheSourceIsNotConfigured()
    {
        var source = new RagStorageStatisticsSource(new SingleStoreResolver(new InMemoryVectorStore()));

        var card = await source.CollectAsync(Context("t1"), Ct);

        Assert.Equal(StorageSourceState.NotConfigured, card.State);
    }
}
