using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using System.Text;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

/// <summary>
///
/// approximates the "preview → apply suggestions → generate description →
/// index" end-to-end scenario at the Application layer, wiring the preview
/// service and the management service together the way the controller does.
/// Proves the indexed document is exactly what was previewed — same content,
/// same applied title/keywords/description — and that the preview cannot be
/// replayed to index a second time.
/// </summary>
public sealed class RagUploadPreviewIntegrationTests
{
    [Fact]
    public async Task PreviewGenerateDescriptionThenConsume_IndexesExactlyWhatWasReviewed()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var embeddings = new CapturingEmbeddingGenerator();
        var rag = new DefaultRagService(vectors, embeddings);
        var management = new DefaultRagManagementService(
            catalog,
            vectors,
            rag,
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 20,
            chunkerFactory: new DefaultChunkerFactory());

        var previewService = new DefaultRagDocumentPreviewService(
            catalog,
            new PassthroughDocumentContentExtractor(),
            new DefaultChunkerFactory(),
            new HeuristicMetadataSuggestionService(),
            new StubLlmDescriptionSuggestionService(),
            new InMemoryRagDocumentPreviewCache());

        var collection = await management.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Policies", "Company policies", 2),
            cancellationToken: TestContext.Current.CancellationToken);

        var options = new ChunkingOptions
        {
            Strategy = ChunkingStrategyKind.MarkdownAware,
            MaxTokensPerChunk = 20,
            OverlapTokens = 0,
            SemanticBreakpointPercentile = 0.85
        };
        var bytes = Encoding.UTF8.GetBytes(
            "# Refund Policy\n\nCustomers can request a refund within thirty days of purchase, " +
            "provided the receipt is presented at the store.");

        var preview = await previewService.CreatePreviewAsync(
            "tenant-a", collection.Id, "refund.md", "text/markdown", bytes.Length, new MemoryStream(bytes),
            options, TestContext.Current.CancellationToken);
        Assert.Equal("Refund Policy", preview.Suggestions.SuggestedTitle);

        var description = await previewService.GenerateDescriptionAsync(
            "tenant-a", preview.PreviewId, 500, null, TestContext.Current.CancellationToken);

        var content = await previewService.ConsumePreviewAsync(
            "tenant-a", collection.Id, preview.PreviewId, bytes, options, TestContext.Current.CancellationToken);

        var document = await management.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand(
                preview.Suggestions.SuggestedTitle,
                description.Description,
                preview.Suggestions.SuggestedKeywords,
                3,
                "refund.md",
                "text/markdown",
                content.Text),
            options,
            TestContext.Current.CancellationToken);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        Assert.Equal("Refund Policy", document.Title);
        Assert.Equal(description.Description, document.Description);
        Assert.NotEmpty(vectors.Records);
        var indexedText = string.Join(
            "\n",
            vectors.Records.Select(record =>
                record.Metadata![RagMetadataKeys.Content].ToString()));
        Assert.Contains("refund", indexedText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("receipt", indexedText, StringComparison.OrdinalIgnoreCase);

        // Single-use: the preview cannot be replayed to index a second document.
        await Assert.ThrowsAsync<RagPreviewNotFoundException>(() => previewService.ConsumePreviewAsync(
            "tenant-a", collection.Id, preview.PreviewId, bytes, options,
            TestContext.Current.CancellationToken).AsTask());
    }

    private sealed class PassthroughDocumentContentExtractor : IDocumentContentExtractor
    {
        public async Task<DocumentContent> ExtractAsync(
            Stream stream,
            string fileName,
            string? contentType,
            CancellationToken cancellationToken = default)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            var text = await reader.ReadToEndAsync(cancellationToken);
            return new DocumentContent(text);
        }
    }

    private sealed class StubLlmDescriptionSuggestionService : ILlmDescriptionSuggestionService
    {
        public ValueTask<RagLlmDescriptionResult> GenerateAsync(
            string tenantId,
            string extractedText,
            string suggestedTitle,
            IReadOnlyList<string> suggestedKeywords,
            int maxCharacters,
            string? language,
            int maxInputTokens,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new RagLlmDescriptionResult(
                "Customers can request a refund within thirty days.",
                0.9,
                ["thirty days"],
                "test-model",
                50,
                10));
    }
}
