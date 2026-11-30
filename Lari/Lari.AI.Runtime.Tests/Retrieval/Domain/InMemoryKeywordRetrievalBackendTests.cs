using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

public sealed class InMemoryKeywordRetrievalBackendTests
{
    [Fact]
    public async Task Search_WithADocumentFilter_ReturnsThatDocumentsChunksEvenWhenOthersRankHigher()
    {
        IKeywordRetrievalBackend backend = new InMemoryKeywordRetrievalBackend();
        for (var i = 0; i < 6; i++)
        {
            await backend.IndexAsync(
                "c",
                $"d1-{i}",
                "cloud pricing details",
                new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "d1", [RagMetadataKeys.ChunkIndex] = i },
                TestContext.Current.CancellationToken);
        }

        await backend.IndexAsync(
            "c",
            "d2-0",
            "cloud storage",
            new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "d2", [RagMetadataKeys.ChunkIndex] = 0 },
            TestContext.Current.CancellationToken);

        var unfiltered = await backend.SearchAsync("c", "cloud pricing", 5, TestContext.Current.CancellationToken);
        var filtered = await backend.SearchAsync("c", "cloud pricing", 5, "d2", TestContext.Current.CancellationToken);

        Assert.DoesNotContain(unfiltered, result => result.Id == "d2-0");
        Assert.Equal("d2-0", Assert.Single(filtered).Id);
    }

    [Fact]
    public async Task Search_WithoutADocumentFilter_KeepsTheCollectionWideBehaviour()
    {
        IKeywordRetrievalBackend backend = new InMemoryKeywordRetrievalBackend();
        await backend.IndexAsync("c", "a", "cloud pricing", null, TestContext.Current.CancellationToken);

        var results = await backend.SearchAsync("c", "cloud", 5, null, TestContext.Current.CancellationToken);

        Assert.Single(results);
    }
}
