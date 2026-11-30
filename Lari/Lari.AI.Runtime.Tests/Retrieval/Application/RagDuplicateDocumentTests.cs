using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

/// <summary>
/// A collection holds one document per content. The check lives in <c>AddDocumentAsync</c> (and <c>UpdateDocumentAsync</c>),
/// so upload, text and batch import share it, and the catalog's unique index on <c>(collectionId, contentHash)</c> stops two
/// requests that race.
/// </summary>
public sealed class RagDuplicateDocumentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(DefaultRagManagementService Service, InMemoryRagCatalogStore Catalog, TestVectorStore Vectors, RagCollectionRecord Collection)> BuildAsync()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 500,
            chunkerFactory: new DefaultChunkerFactory());
        var collection = await service.CreateCollectionAsync(
            "tenant-a", new SaveRagCollectionCommand("Policies", "Company policies", 2), cancellationToken: Ct);
        return (service, catalog, vectors, collection);
    }

    private static SaveRagDocumentCommand Command(string content, string title = "Refunds")
        => new(title, null, [], 3, "refunds.md", "text/markdown", content);

    [Fact]
    public async Task TheSameContentTwice_ThrowsTheDuplicateNamingTheExistingDocument_AndIndexesNothingAgain()
    {
        var (service, _, vectors, collection) = await BuildAsync();
        var first = await service.AddDocumentAsync(collection.Id, "tenant-a", Command("Customers can request a refund."), Ct);
        var indexed = vectors.Records.Count;

        var duplicate = await Assert.ThrowsAsync<RagDuplicateDocumentException>(async () =>
            await service.AddDocumentAsync(collection.Id, "tenant-a", Command("Customers can request a refund.", "Another title"), Ct));

        Assert.Equal(first.Id, duplicate.ExistingDocumentId);
        Assert.Equal("Refunds", duplicate.ExistingTitle);
        Assert.Equal(collection.Id, duplicate.CollectionId);
        Assert.Equal(RagContentHash.Compute("Customers can request a refund."), duplicate.ContentHash);
        Assert.Contains(first.Id.ToString(), duplicate.Message, StringComparison.Ordinal);
        Assert.Equal(indexed, vectors.Records.Count);
    }

    [Fact]
    public async Task LineEndingsDoNotMakeADifferentDocument_ButOtherContentAndOtherCollectionsDo()
    {
        var (service, _, _, collection) = await BuildAsync();
        await service.AddDocumentAsync(collection.Id, "tenant-a", Command("line one\nline two"), Ct);

        await Assert.ThrowsAsync<RagDuplicateDocumentException>(async () =>
            await service.AddDocumentAsync(collection.Id, "tenant-a", Command("line one\r\nline two"), Ct));

        await service.AddDocumentAsync(collection.Id, "tenant-a", Command("different content"), Ct);
        var other = await service.CreateCollectionAsync(
            "tenant-a", new SaveRagCollectionCommand("Other", "Another collection", 2), cancellationToken: Ct);
        await service.AddDocumentAsync(other.Id, "tenant-a", Command("line one\nline two"), Ct);
    }

    [Fact]
    public async Task AFailedDocumentWithTheSameContent_IsRemovedAndTheContentCanBeUploadedAgain()
    {
        var (service, catalog, _, collection) = await BuildAsync();
        var first = await service.AddDocumentAsync(collection.Id, "tenant-a", Command("Customers can request a refund."), Ct);
        await catalog.UpsertDocumentAsync(first with { Status = RagDocumentStatus.Failed, Error = "boom", ChunkIds = [] }, Ct);

        var second = await service.AddDocumentAsync(collection.Id, "tenant-a", Command("Customers can request a refund."), Ct);

        Assert.NotEqual(first.Id, second.Id);
        Assert.Null(await catalog.GetDocumentAsync(first.Id, "tenant-a", Ct));
        Assert.Equal(RagDocumentStatus.Ready, second.Status);
    }

    [Fact]
    public async Task ADocumentBeingDeleted_StillHoldsItsContent()
    {
        var (service, catalog, _, collection) = await BuildAsync();
        var first = await service.AddDocumentAsync(collection.Id, "tenant-a", Command("Customers can request a refund."), Ct);
        await catalog.UpsertDocumentAsync(first with { Status = RagDocumentStatus.Deleting }, Ct);

        var duplicate = await Assert.ThrowsAsync<RagDuplicateDocumentException>(async () =>
            await service.AddDocumentAsync(collection.Id, "tenant-a", Command("Customers can request a refund."), Ct));

        Assert.Equal(RagDocumentStatus.Deleting, duplicate.ExistingStatus);
    }

    [Fact]
    public async Task TwoRequestsOfTheSameContentThatRaceAreStoppedByTheCatalog_OneSucceeds()
    {
        var (service, catalog, _, collection) = await BuildAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            try
            {
                return await service.AddDocumentAsync(collection.Id, "tenant-a", Command("Customers can request a refund."), Ct);
            }
            catch (RagDuplicateDocumentException)
            {
                return null;
            }
        }));

        Assert.Single(results, result => result is not null);
        Assert.Single(await catalog.ListDocumentsAsync(collection.Id, "tenant-a", Ct));
    }

    [Fact]
    public async Task UpdatingADocumentToAnotherDocumentsContent_IsADuplicate_AndToItsOwnContentIsNot()
    {
        var (service, _, _, collection) = await BuildAsync();
        var first = await service.AddDocumentAsync(collection.Id, "tenant-a", Command("first content"), Ct);
        var second = await service.AddDocumentAsync(collection.Id, "tenant-a", Command("second content", "Second"), Ct);

        var duplicate = await Assert.ThrowsAsync<RagDuplicateDocumentException>(async () =>
            await service.UpdateDocumentAsync(second.Id, "tenant-a", Command("first content", "Second"), Ct));
        Assert.Equal(first.Id, duplicate.ExistingDocumentId);

        var same = await service.UpdateDocumentAsync(first.Id, "tenant-a", Command("first content", "Renamed"), Ct);
        Assert.Equal("Renamed", same!.Title);
    }

    [Fact]
    public async Task ReplacingADuplicateUpdatesTheExistingDocumentWithTheNewChunkingOptions()
    {
        var (service, _, _, collection) = await BuildAsync();
        var first = await service.AddDocumentAsync(collection.Id, "tenant-a", Command("first content"), Ct);
        var options = new ChunkingOptions { MaxTokensPerChunk = 120, OverlapTokens = 10 };

        var updated = await service.UpdateDocumentAsync(first.Id, "tenant-a", Command("first content", "New title"), options, Ct);

        Assert.Equal(first.Id, updated!.Id);
        Assert.Equal("New title", updated.Title);
        Assert.Equal(options, updated.IndexingOptions);
        Assert.Equal(RagDocumentStatus.Ready, updated.Status);
    }
}
