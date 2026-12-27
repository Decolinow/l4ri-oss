using Lari.AI.Core.Retrieval.Domain;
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

    /// <summary>Sentences ending with "z" or "q" get an embedding apart from the others, so only the last distance is a breakpoint.</summary>
    private sealed class StepGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata => new("test");

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var embeddings = new GeneratedEmbeddings<Embedding<float>>(
                values.Select(value => new Embedding<float>(value.Contains("Last") ? new float[] { 0f, 1f } : new float[] { 1f, 0.01f })));
            return Task.FromResult(embeddings);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task EveryChunkRecordsTheCharacterRangeOfItsSentences()
    {
        // Two spaces and line breaks between sentences: the chunk joins them with one space, the range is that of the source text.
        const string text = "  Alpha one two three.  Bravo one two three.\n\nCharlie one two three.\nLast sentence apart.";
        var chunker = new SemanticSimilarityChunker(new StepGenerator());

        var chunks = (await chunker.ChunkAsync(text, maxTokensPerChunk: 12, overlapTokens: 0, TestContext.Current.CancellationToken)).ToList();

        Assert.True(chunks.Count >= 2);
        foreach (var chunk in chunks)
        {
            var start = (int)chunk.Metadata![RagMetadataKeys.CharStart];
            var end = (int)chunk.Metadata[RagMetadataKeys.CharEnd];
            Assert.Equal(
                chunk.Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
                text[start..end].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
    }

    [Fact]
    public async Task SentencesPackedToTheBudget_StillLeaveRoomForTheOverlap()
    {
        // Each sentence is 5 tokens; a budget of 12 used to pack two (10 tokens) and the 4-token overlap then no longer fitted, so it was dropped.
        const string text = "Alpha one two three. Bravo one two three. Charlie one two three. Delta one two three. Echo one two three. Last sentence apart.";
        var chunker = new SemanticSimilarityChunker(new StepGenerator());

        var chunks = (await chunker.ChunkAsync(text, maxTokensPerChunk: 12, overlapTokens: 4, TestContext.Current.CancellationToken)).ToList();

        Assert.True(chunks.Count >= 3);
        Assert.All(chunks, chunk => Assert.True(chunk.TokenCount <= 12));
        // Every chunk after the first starts with the tail of the one before it.
        for (var index = 1; index < chunks.Count; index++)
        {
            var previousWords = chunks[index - 1].Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            Assert.Contains(previousWords[^1], chunks[index].Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(3));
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
