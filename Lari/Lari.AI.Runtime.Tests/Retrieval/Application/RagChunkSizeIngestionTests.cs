using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

/// <summary>
/// The chunk size reaches the real ingestion path (the management service that indexes a document, with the real chunker
/// factory). The Markdown-aware chunker first splits a document structurally: a heading always starts a new chunk, so a
/// document of many small sections has one chunk per section whatever the token limit is. The limit decides the chunk
/// count only inside a section.
/// </summary>
public sealed class RagChunkSizeIngestionTests
{
    private const string Paragraph =
        "The lighthouse keeper logs the tide, the wind and the passing ships every morning, repairs the lamp after storms, "
        + "walks the gallery at dusk to check the glass, and reports each season to the harbour office in writing so that "
        + "the charts of the coast stay current for every captain who sails past.";

    [Fact]
    public async Task OneLongSection_GivesMoreChunksWithASmallLimitThanWithALargeOne()
    {
        var text = "# Harbour log\n\n" + string.Join("\n\n", Enumerable.Repeat(Paragraph, 8)) + "\n";

        var small = await IndexAsync(text, maxTokensPerChunk: 60);
        var large = await IndexAsync(text, maxTokensPerChunk: 800);

        Assert.Equal(1, large);
        Assert.True(small >= 8, $"{small} chunks with 60 tokens, {large} with 800.");
    }

    [Fact]
    public async Task ManySmallSections_GiveOneChunkPerSectionWhateverTheLimitIs()
    {
        var text = "# Harbour log\n\n" + string.Join(
            "\n\n",
            Enumerable.Range(1, 9).Select(index => $"## Section {index}\n\nThe lighthouse keeper of station {index} logs the tide."));

        var small = await IndexAsync(text, maxTokensPerChunk: 60);
        var large = await IndexAsync(text, maxTokensPerChunk: 800);

        Assert.Equal(9, small);
        Assert.Equal(small, large);
    }

    private static async Task<int> IndexAsync(string text, int maxTokensPerChunk)
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var rag = new DefaultRagService(vectors, new CapturingEmbeddingGenerator());
        var management = new DefaultRagManagementService(
            catalog,
            vectors,
            rag,
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 500,
            chunkerFactory: new DefaultChunkerFactory());
        var collection = await management.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Log", "Harbour log", 2),
            cancellationToken: TestContext.Current.CancellationToken);

        var document = await management.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("log", null, [], 3, "log.md", "text/markdown", text),
            new ChunkingOptions
            {
                Strategy = ChunkingStrategyKind.MarkdownAware,
                MaxTokensPerChunk = maxTokensPerChunk,
                OverlapTokens = 0,
                SemanticBreakpointPercentile = 0.85
            },
            TestContext.Current.CancellationToken);

        return document.ChunkIds.Count;
    }
}
