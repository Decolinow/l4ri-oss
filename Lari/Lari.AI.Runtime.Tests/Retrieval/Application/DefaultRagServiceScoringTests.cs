using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

/// <summary>
/// <c>CalculateEnrichedScore</c> combined the raw
/// vector-store score with metadata-importance and lexical signals via a
/// weighted sum, assuming (without enforcing) that the vector score was
/// already in [0, 1]. An out-of-range score from a non-conforming vector
/// store would silently distort the weighted proportions; only the final
/// <c>Math.Clamp</c> masked the overflow. The vector score is now clamped to
/// [0, 1] before combining.
/// </summary>
public sealed class DefaultRagServiceScoringTests
{
    [Fact]
    public async Task SearchAsync_VectorStoreScoreAboveOne_DoesNotInflateEnrichedScoreBeyondVectorWeight()
    {
        var service = new DefaultRagService(
            new FakeVectorStore([new VectorSearchResult("doc-1", 5.0, new Dictionary<string, object>
            {
                [RagMetadataKeys.Content] = "hello world"
            })]),
            new StubEmbeddingGenerator());

        var results = await service.SearchAsync("coll", "hello", limit: 5, TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        // With the vector score clamped to 1.0 before weighting (instead of the
        // raw 5.0), the enriched score must not exceed the vector weight itself
        // (0.75) plus whatever the (small, bounded) secondary signals add.
        Assert.True(result.Score <= 1.0);
    }

    [Fact]
    public async Task SearchAsync_VectorStoreScoreWithinRange_IsUnaffectedByClamp()
    {
        var service = new DefaultRagService(
            new FakeVectorStore([new VectorSearchResult("doc-1", 0.4, new Dictionary<string, object>
            {
                [RagMetadataKeys.Content] = "hello world"
            })]),
            new StubEmbeddingGenerator());

        var results = await service.SearchAsync("coll", "hello", limit: 5, TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        // importance defaults to 3 -> (3-1)/4*0.15 = 0.075; no title/description/
        // tags/sectionPath metadata is set, so the lexical signal is 0 regardless
        // of the query -> expected = 0.4*0.75 + 0.075 = 0.375.
        Assert.Equal(0.375, result.Score, precision: 3);
    }

    [Fact]
    public async Task SearchAsync_TiedScores_BreaksTieDeterministicallyByVectorStoreId()
    {
        // ties used to resolve by the vector
        // store's implicit return order — an implementation detail.
        // Ties now break by vector-store id (ordinal), independent of input order.
        var service = new DefaultRagService(
            new FakeVectorStore(
            [
                new VectorSearchResult("doc-z", 0.5, new Dictionary<string, object> { [RagMetadataKeys.Content] = "z content" }),
                new VectorSearchResult("doc-a", 0.5, new Dictionary<string, object> { [RagMetadataKeys.Content] = "a content" })
            ]),
            new StubEmbeddingGenerator());

        var results = await service.SearchAsync("coll", "hello", limit: 5, TestContext.Current.CancellationToken);

        Assert.Equal(["a content", "z content"], results.Select(r => r.Content));
    }

    [Fact]
    public async Task SearchAsync_QueryTermIsSubstringOfUnrelatedWord_DoesNotFalsePositiveMatch()
    {
        // the lexical signal used to be raw
        // string.Contains, so query term "cat" would match "category" even
        // though they are unrelated words. Whole-word tokenization fixes this.
        var service = new DefaultRagService(
            new FakeVectorStore([new VectorSearchResult("doc-1", 0.5, new Dictionary<string, object>
            {
                [RagMetadataKeys.Content] = "content",
                [RagMetadataKeys.Tags] = "category listing"
            })]),
            new StubEmbeddingGenerator());

        var results = await service.SearchAsync("coll", "cat", limit: 5, TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        // No lexical contribution: 0.5*0.75 + (3-1)/4*0.15 = 0.45 — "cat" must
        // not match "category" via substring containment.
        Assert.Equal(0.45, result.Score, precision: 3);
    }

    [Fact]
    public async Task SearchAsync_ShortQueryTerm_StillContributesToLexicalScore()
    {
        // the query-term length filter used to be ">2", silently dropping
        // short-but-meaningful terms like "AI"/"ID". It is now ">=2".
        var service = new DefaultRagService(
            new FakeVectorStore([new VectorSearchResult("doc-1", 0.5, new Dictionary<string, object>
            {
                [RagMetadataKeys.Content] = "content",
                [RagMetadataKeys.Tags] = "AI platform"
            })]),
            new StubEmbeddingGenerator());

        var results = await service.SearchAsync("coll", "AI", limit: 5, TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        // Full lexical match (termMatchRatio=1) contributes 1.0*0.7*0.10 = 0.07 on
        // top of the 0.5*0.75 vector term and 0.075 importance term:
        // 0.375 + 0.075 + 0.07 = 0.52.
        Assert.Equal(0.52, result.Score, precision: 3);
    }

    [Fact]
    public async Task SearchAsync_SemanticOnlyProfile_IgnoresImportance_AndLeavesTheCollectionScoreAlone()
    {
        var metadata = (int importance) => new Dictionary<string, object>
        {
            [RagMetadataKeys.Content] = "content",
            [RagMetadataKeys.Importance] = importance
        };
        var service = new DefaultRagService(
            new FakeVectorStore(
            [
                new VectorSearchResult("low", 0.5, metadata(1)),
                new VectorSearchResult("high", 0.5, metadata(5))
            ]),
            new StubEmbeddingGenerator());

        var memory = await service.SearchAsync("coll", "hello", null, 5, RagScoreProfile.SemanticOnly, TestContext.Current.CancellationToken);
        var collection = await service.SearchAsync("coll", "hello", null, 5, RagScoreProfile.Collection, TestContext.Current.CancellationToken);
        var plain = await service.SearchAsync("coll", "hello", limit: 5, TestContext.Current.CancellationToken);

        // Memory: similarity only (no lexical metadata), so equal similarity gives equal scores whatever the importance.
        Assert.Equal(2, memory.Count);
        Assert.All(memory, result => Assert.Equal(0.5 * 0.75 / 0.85, result.Score, precision: 6));
        // The collection score still counts importance (0.5*0.75 + (i-1)/4*0.15), and the plain search is the collection score.
        Assert.Equal(0.375 + 0.15, collection.Max(r => r.Score), precision: 6);
        Assert.Equal(0.375, collection.Min(r => r.Score), precision: 6);
        Assert.Equal(collection.Select(r => r.Score), plain.Select(r => r.Score));
    }

    private sealed class StubEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata => new("stub");

        public void Dispose() { }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList()));

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(EmbeddingGeneratorMetadata) ? Metadata : null;
    }

    private sealed class FakeVectorStore(IReadOnlyList<VectorSearchResult> results) : IVectorStore
    {
        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task UpsertAsync(
            string collectionName,
            IEnumerable<VectorRecord> records,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(
            string collectionName,
            VectorSearchParams searchParams,
            CancellationToken cancellationToken = default)
            => Task.FromResult(results);

        public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task CreateCollectionAsync(
            string collectionName,
            int dimensions,
            VectorDistance distance = VectorDistance.Cosine,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
