using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// The verbatim fallback of the Neo4j entity backend (no extractor, no entity, no mention) scores by position like the in-process graph
/// backend, instead of giving every hit 1.0, so a graph-and-vector fusion can tell the best hit of the list from the last.
/// </summary>
public sealed class EntityGraphRetrievalBackendFallbackScoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<IReadOnlyList<RankedResult>> SearchAsync(int chunkCount)
    {
        var store = new Mock<IGraphDocumentStore>();
        store
            .Setup(candidate => candidate.SearchAsync("tenant-a", "access review", 20, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<GraphChunk>)Enumerable.Range(0, chunkCount)
                .Select(index => new GraphChunk($"doc-{index}", index, $"access review step {index}", null, "paragraph"))
                .ToList());

        // Without an extractor the driver is never touched.
        var backend = new EntityGraphRetrievalBackend(driver: null!, store.Object, entityExtractor: null);
        return await backend.SearchAsync("tenant-a", "access review", 20, cancellationToken: Ct);
    }

    [Fact]
    public async Task TheFallbackScoreFallsWithThePosition_AndTheBestOfEveryListIsOne()
    {
        var one = await SearchAsync(1);
        var four = await SearchAsync(4);

        Assert.Equal(1.0, Assert.Single(one).Score);
        Assert.Equal([1.0, 0.75, 0.5, 0.25], four.Select(result => result.Score));
        Assert.All(four, result => Assert.Equal("graph", result.Strategy));
    }
}
