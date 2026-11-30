using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Ranking;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain.Ranking;

public class MemoryRerankerAdapterTests
{
    private class FakeReranker : IReranker
    {
        private readonly Func<string, IReadOnlyList<RankedResult>, IReadOnlyList<RankedResult>> _rerankFunc;

        public FakeReranker(Func<string, IReadOnlyList<RankedResult>, IReadOnlyList<RankedResult>> rerankFunc)
        {
            _rerankFunc = rerankFunc;
        }

        public string Name => "FakeReranker";

        public Task<IReadOnlyList<RankedResult>> RerankAsync(
            string query,
            IReadOnlyList<RankedResult> candidates,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_rerankFunc(query, candidates));
        }
    }

    [Fact]
    public async Task RerankAsync_MapsMemorySearchResultToRankedResult()
    {
        // Arrange
        IReadOnlyList<RankedResult>? capturedCandidates = null;
        var reranker = new FakeReranker((query, candidates) =>
        {
            capturedCandidates = candidates;
            return candidates;
        });
        var adapter = new MemoryRerankerAdapter(reranker);

        var candidates = new List<MemorySearchResult>
        {
            new("mem-1", "Content 1", 0.8, "session-1", "category-1", 3, "reason-1", DateTimeOffset.UtcNow)
        };

        // Act
        await adapter.RerankAsync(candidates, "test query", TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(capturedCandidates);
        Assert.Single(capturedCandidates);
        Assert.Equal("mem-1", capturedCandidates[0].Id);
        Assert.Equal("Content 1", capturedCandidates[0].Content);
        Assert.Equal(0.8, capturedCandidates[0].Score);
        Assert.Equal("memory", capturedCandidates[0].Strategy);
    }

    [Fact]
    public async Task RerankAsync_PreservesMetadata()
    {
        // Arrange
        IReadOnlyList<RankedResult>? capturedCandidates = null;
        var reranker = new FakeReranker((query, candidates) =>
        {
            capturedCandidates = candidates;
            return candidates;
        });
        var adapter = new MemoryRerankerAdapter(reranker);

        var createdAt = DateTimeOffset.UtcNow;
        var referencedChunks = new List<ReferencedChunk>
        {
            new("chunk-1", "Chunk content", "doc-1", 0)
        };
        var candidates = new List<MemorySearchResult>
        {
            new("mem-1", "Content 1", 0.8, "session-1", "category-1", 3, "reason-1", createdAt, referencedChunks)
        };

        // Act
        await adapter.RerankAsync(candidates, "test query", TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(capturedCandidates);
        Assert.NotNull(capturedCandidates[0].Metadata);
        var metadata = capturedCandidates[0].Metadata!;
        Assert.Equal("session-1", metadata["sessionId"]);
        Assert.Equal("category-1", metadata["category"]);
        Assert.Equal(3, metadata["importance"]);
        Assert.Equal("reason-1", metadata["reason"]);
        Assert.Equal(createdAt.ToString("o"), metadata["createdAt"]);
        Assert.Equal(referencedChunks, metadata["referencedChunks"]);
    }

    [Fact]
    public async Task RerankAsync_MapsBackToMemorySearchResult()
    {
        // Arrange
        var reranker = new FakeReranker((query, candidates) =>
        {
            // Reverse the order to verify mapping back
            return candidates.Reverse().ToList();
        });
        var adapter = new MemoryRerankerAdapter(reranker);

        var createdAt = DateTimeOffset.UtcNow;
        var candidates = new List<MemorySearchResult>
        {
            new("mem-1", "Content 1", 0.8, "session-1", "category-1", 3, "reason-1", createdAt),
            new("mem-2", "Content 2", 0.7, "session-2", "category-2", 4, "reason-2", createdAt)
        };

        // Act
        var result = await adapter.RerankAsync(candidates, "test query", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, result.Count);
        Assert.Equal("mem-2", result[0].Id); // Reversed
        Assert.Equal("mem-1", result[1].Id);
        Assert.Equal("session-2", result[0].SessionId);
        Assert.Equal("category-2", result[0].Category);
        Assert.Equal(4, result[0].Importance);
        Assert.Equal("reason-2", result[0].Reason);
    }

    [Fact]
    public async Task RerankAsync_CapsCandidatesAt50()
    {
        // Arrange
        IReadOnlyList<RankedResult>? capturedCandidates = null;
        var reranker = new FakeReranker((query, candidates) =>
        {
            capturedCandidates = candidates;
            return candidates;
        });
        var adapter = new MemoryRerankerAdapter(reranker);

        var candidates = Enumerable.Range(1, 60)
            .Select(i => new MemorySearchResult($"mem-{i}", $"Content {i}", 0.5, "session-1", "category-1", 3, "reason", DateTimeOffset.UtcNow))
            .ToList();

        // Act
        await adapter.RerankAsync(candidates, "test query", TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(capturedCandidates);
        Assert.Equal(50, capturedCandidates.Count);
    }

    [Fact]
    public async Task RerankAsync_WithEmptyCandidates_ReturnsEmpty()
    {
        // Arrange
        var reranker = new FakeReranker((query, candidates) => candidates);
        var adapter = new MemoryRerankerAdapter(reranker);

        var candidates = new List<MemorySearchResult>();

        // Act
        var result = await adapter.RerankAsync(candidates, "test query", TestContext.Current.CancellationToken);

        // Assert
        Assert.Empty(result);
    }
}
