using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// HyDE searches the query and the hypothetical answers together: one embedding batch, the lexical term against the query as typed,
/// and one list per text, so the hypothetical answers do not outvote the query.
/// </summary>
public sealed class HydeListFusionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheQueryAndTheHypotheticalAnswersAreEmbeddedInOneBatch_AndScoredAgainstTheQuery()
    {
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                new VectorSearchResult("1", 0.5, new Dictionary<string, object>
                {
                    [RagMetadataKeys.Content] = "text",
                    [RagMetadataKeys.Title] = "quarterly review"
                })
            ]
        };
        var embeddings = new CapturingEmbeddingGenerator();
        var service = new DefaultRagService(vectors, embeddings);

        var plain = await service.SearchAsync("c", "quarterly review", 5, Ct);
        var lists = await ((IRagMultiQuerySearch)service).SearchManyAsync(
            "c", ["quarterly review", "something else", "another thing"], "quarterly review", null, 5, Ct);

        Assert.Equal([1, 3], embeddings.BatchSizes);
        Assert.Equal(3, lists.Count);
        Assert.All(lists, list => Assert.Equal(plain[0].Score, Assert.Single(list).Score, 10));
    }

    [Fact]
    public async Task AChunkFoundByOneHypotheticalAnswerOnly_DoesNotOutrankTheChunkTheQueryFound()
    {
        var rag = new ListedRagService(new Dictionary<string, (string Id, double Score)[]>
        {
            ["original"] = [("a", 0.8), ("b", 0.5)],
            ["h1"] = [("c", 0.95), ("a", 0.3)],
            ["h2"] = [("a", 0.6), ("b", 0.3)],
            ["h3"] = [("a", 0.6), ("b", 0.3)]
        });
        var catalog = new InMemoryRagCatalogStore();
        var collection = new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = "tenant-a",
            Name = "hyde",
            VectorStoreName = "hyde-store",
            EmbeddingDimensions = 2,
            HybridConfig = new HybridSearchConfig { HyDEEnabled = true, HyDECount = 3 }
        };
        await catalog.UpsertCollectionAsync(collection, cancellationToken: Ct);
        var service = new DefaultRagManagementService(
            catalog,
            new TestVectorStore(),
            rag,
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 20,
            queryExpander: new FixedQueryExpander("h1", "h2", "h3"));

        var results = await service.SearchCollectionAsync("hyde", "tenant-a", "original", 5, cancellationToken: Ct);

        Assert.Equal(["a", "c", "b"], results.Select(result => result.Content));
        // Half the query's own score, half the mean over the answers; a list without the chunk gives it that list's lowest score.
        Assert.Equal((0.5 * 0.8) + (0.5 * (0.3 + 0.6 + 0.6) / 3), results[0].Score, 10);
        Assert.Equal((0.5 * 0.5) + (0.5 * (0.95 + 0.3 + 0.3) / 3), results[1].Score, 10);
        Assert.Equal(1, rag.MultiQueryCalls);
    }

    private sealed class ListedRagService(IReadOnlyDictionary<string, (string Id, double Score)[]> lists) : IRagService, IRagMultiQuerySearch
    {
        public int MultiQueryCalls { get; private set; }

        public Task IngestAsync(string collectionName, IEnumerable<RagDocument> documents, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<RagQueryResult>> SearchAsync(string collectionName, string query, int limit, CancellationToken cancellationToken)
            => Task.FromResult(List(query));

        public Task<IReadOnlyList<RagQueryResult>> SearchAsync(
            string collectionName, string query, IDictionary<string, object> filter, int limit, CancellationToken cancellationToken)
            => Task.FromResult(List(query));

        public Task<IReadOnlyList<IReadOnlyList<RagQueryResult>>> SearchManyAsync(
            string collectionName, IReadOnlyList<string> queries, string lexicalQuery, IDictionary<string, object>? filter, int limit,
            CancellationToken cancellationToken)
        {
            MultiQueryCalls++;
            return Task.FromResult<IReadOnlyList<IReadOnlyList<RagQueryResult>>>(queries.Select(List).ToList());
        }

        private IReadOnlyList<RagQueryResult> List(string query)
            => lists[query].Select(hit => new RagQueryResult(hit.Id, hit.Score, new Dictionary<string, object>
            {
                [RagMetadataKeys.DocumentId] = hit.Id,
                [RagMetadataKeys.ChunkIndex] = 0
            })).ToList();
    }
}
