using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Retrieval.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

public sealed class InMemoryGraphDocumentStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static GraphDocument Document(Guid collectionId, string content) => new(
        Guid.NewGuid(),
        "tenant-a",
        "Doc",
        "doc.md",
        [new GraphChunk($"{Guid.NewGuid()}-0", 0, content, null, null)])
    {
        CollectionId = collectionId
    };

    [Fact]
    public async Task SearchAsync_WithACollection_ReturnsOnlyChunksOfThatCollection()
    {
        var store = new InMemoryGraphDocumentStore();
        var collectionA = Guid.NewGuid();
        var collectionB = Guid.NewGuid();
        await store.IndexDocumentAsync(Document(collectionA, "refund policy of A"), Ct);
        await store.IndexDocumentAsync(Document(collectionB, "refund policy of B"), Ct);

        var results = await store.SearchAsync("tenant-a", "refund", 10, collectionA, Ct);

        Assert.Equal(["refund policy of A"], results.Select(chunk => chunk.Content));
    }

    [Fact]
    public async Task SearchAsync_WithoutACollection_ReturnsChunksOfEveryCollectionOfTheTenant()
    {
        var store = new InMemoryGraphDocumentStore();
        await store.IndexDocumentAsync(Document(Guid.NewGuid(), "refund policy of A"), Ct);
        await store.IndexDocumentAsync(Document(Guid.NewGuid(), "refund policy of B"), Ct);

        var results = await store.SearchAsync("tenant-a", "refund", 10, cancellationToken: Ct);

        Assert.Equal(2, results.Count);
    }

    [Fact]
    public async Task SearchAsync_WithACollection_DoesNotReturnDocumentsIndexedWithoutOne()
    {
        var store = new InMemoryGraphDocumentStore();
        var collection = Guid.NewGuid();
        await store.IndexDocumentAsync(Document(collection, "refund policy of A") with { CollectionId = null }, Ct);

        Assert.Empty(await store.SearchAsync("tenant-a", "refund", 10, collection, Ct));
    }

    private static GraphDocument Chunks(Guid collectionId, params GraphChunk[] chunks) => new(Guid.NewGuid(), "tenant-a", "Doc", "doc.md", chunks)
    {
        CollectionId = collectionId
    };

    private static GraphChunk Chunk(int index, string content, string? section = null, params GraphEntity[] entities)
        => new($"c{index}", index, content, section, null, entities);

    [Fact]
    public async Task SearchAsync_MultiWordQuery_MatchesAnyTermAndRanksByTheNumberOfMatchedTerms()
    {
        var store = new InMemoryGraphDocumentStore();
        var collection = Guid.NewGuid();
        await store.IndexDocumentAsync(Chunks(
            collection,
            Chunk(0, "Refunds are paid back within ten days."),
            Chunk(1, "The refund policy of the shop covers damaged goods."),
            Chunk(2, "Shipping takes three days and the shop pays for damaged goods."),
            Chunk(3, "Nothing about this topic.")), Ct);

        var results = await store.SearchAsync("tenant-a", "refund policy for damaged goods", 10, collection, Ct);

        // c1 holds refund, policy, damaged and goods; c2 holds damaged and goods; c0 holds none of them as a whole word ("Refunds").
        Assert.Equal(["c1", "c2"], results.Select(chunk => chunk.Id));
    }

    [Fact]
    public async Task SearchAsync_QueryWithNoMatchingTerm_ReturnsNothing()
    {
        var store = new InMemoryGraphDocumentStore();
        await store.IndexDocumentAsync(Chunks(Guid.NewGuid(), Chunk(0, "Refund policy of the shop.")), Ct);

        Assert.Empty(await store.SearchAsync("tenant-a", "zeppelin integration", 10, cancellationToken: Ct));
    }

    [Fact]
    public async Task SearchAsync_QueryOfFunctionWordsOnly_ReturnsNothing()
    {
        var store = new InMemoryGraphDocumentStore();
        await store.IndexDocumentAsync(Chunks(Guid.NewGuid(), Chunk(0, "What is the policy of the shop?")), Ct);

        Assert.Empty(await store.SearchAsync("tenant-a", "what is the", 10, cancellationToken: Ct));
        Assert.Empty(await store.SearchAsync("tenant-a", "   ", 10, cancellationToken: Ct));
    }

    [Fact]
    public async Task SearchAsync_MatchesTheEntitiesAndTheSectionOfAChunkAndIgnoresCase()
    {
        var store = new InMemoryGraphDocumentStore();
        await store.IndexDocumentAsync(Chunks(
            Guid.NewGuid(),
            Chunk(0, "The service is maintained by the platform team.", null, new GraphEntity("tool:ledgerline", "Ledgerline", "tool", "ledgerline")),
            Chunk(1, "Escalation contacts are listed below.", "Operations > On call"),
            Chunk(2, "Unrelated text.")), Ct);

        var byEntity = await store.SearchAsync("tenant-a", "Who owns LEDGERLINE?", 10, cancellationToken: Ct);
        var bySection = await store.SearchAsync("tenant-a", "on call rota", 10, cancellationToken: Ct);

        Assert.Equal(["c0"], byEntity.Select(chunk => chunk.Id));
        Assert.Equal(["c1"], bySection.Select(chunk => chunk.Id));
    }

    [Fact]
    public async Task SearchAsync_EqualScores_AreOrderedByDocumentTitleBeforeTheRandomIds()
    {
        var store = new InMemoryGraphDocumentStore();
        var collection = Guid.NewGuid();
        foreach (var title in new[] { "Zulu", "Alpha", "Mike" })
        {
            await store.IndexDocumentAsync(
                new GraphDocument(Guid.NewGuid(), "tenant-a", title, $"{title}.md", [Chunk(0, $"refund note of {title}")]) { CollectionId = collection }, Ct);
        }

        var results = await store.SearchAsync("tenant-a", "refund", 10, collection, Ct);

        Assert.Equal(["refund note of Alpha", "refund note of Mike", "refund note of Zulu"], results.Select(chunk => chunk.Content));
    }

    [Fact]
    public async Task SearchAsync_EqualScores_AreOrderedByChunkIndexAndLimited()
    {
        var store = new InMemoryGraphDocumentStore();
        var collection = Guid.NewGuid();
        await store.IndexDocumentAsync(Chunks(collection, Chunk(2, "refund two"), Chunk(0, "refund zero"), Chunk(1, "refund one")), Ct);

        var results = await store.SearchAsync("tenant-a", "refund", 2, collection, Ct);

        Assert.Equal(["c0", "c1"], results.Select(chunk => chunk.Id));
    }
}
