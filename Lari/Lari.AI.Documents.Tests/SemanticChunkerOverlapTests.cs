using Lari.AI.Documents;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Documents.Tests;

/// <summary>The semantic chunker applies the overlap also to text of one sentence, and refuses a percentile outside 0 to 1 (NaN included).</summary>
public sealed class SemanticChunkerOverlapTests
{
    private sealed class NeverCalledGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata => new("test");

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("A text of one sentence must not call the embedding model.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task OneLongSentence_IsCutByCharactersAndTheOverlapIsApplied()
    {
        // 49 characters, no sentence break: cut at 40 characters (10 tokens), the 9-character tail gets the last 3 tokens of the first piece.
        const string text = "aaaa bbbb cccc dddd eeee ffff gggg hhhh iiii jjjj";
        var chunker = new SemanticSimilarityChunker(new NeverCalledGenerator());

        var chunks = (await chunker.ChunkAsync(text, maxTokensPerChunk: 10, overlapTokens: 3, TestContext.Current.CancellationToken)).ToList();

        Assert.Equal(2, chunks.Count);
        Assert.StartsWith("ffff gggg hhhh", chunks[1].Content);
        Assert.EndsWith("iiii jjjj", chunks[1].Content);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(-0.1)]
    [InlineData(1.5)]
    public async Task ThePercentileOutsideZeroToOne_IsRefused(double percentile)
    {
        var chunker = new SemanticSimilarityChunker(new NeverCalledGenerator(), percentile);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => chunker.ChunkAsync("One sentence.", 10, 0, TestContext.Current.CancellationToken));
    }
}
