using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>The graph source scores its hits by position and carries the title of the document of each hit.</summary>
public sealed class GraphRetrievalBackendScoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<IReadOnlyList<RankedResult>> SearchAsync(int chunkCount)
    {
        var documentId = Guid.NewGuid();
        var store = new InMemoryGraphDocumentStore();
        await store.IndexDocumentAsync(
            new GraphDocument(
                documentId, "tenant-a", "Access policy", "policy.pdf",
                Enumerable.Range(0, chunkCount)
                    .Select(index => new GraphChunk($"{documentId}-{index}", index, $"access review step {index}", null, "paragraph"))
                    .ToList()),
            Ct);
        return await new GraphRetrievalBackend(store).SearchAsync("tenant-a", "access review", 20, cancellationToken: Ct);
    }

    [Fact]
    public async Task TheScoreFallsWithThePosition_AndTheBestOfEveryListIsOne()
    {
        var one = await SearchAsync(1);
        var four = await SearchAsync(4);

        Assert.Equal(1.0, Assert.Single(one).Score);
        Assert.Equal([1.0, 0.75, 0.5, 0.25], four.Select(result => result.Score));
        Assert.True(four.Select(result => result.Score).Distinct().Count() == 4);
    }

    [Fact]
    public async Task AGraphHitCarriesTheTitleOfItsDocument()
    {
        var results = await SearchAsync(2);

        Assert.All(results, result => Assert.Equal("Access policy", result.Metadata![RagMetadataKeys.Title]));
    }
}
