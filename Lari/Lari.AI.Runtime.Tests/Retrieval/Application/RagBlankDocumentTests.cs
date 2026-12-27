using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

/// <summary>A document whose text is blank (a scan the OCR could not read, a file of empty pages) is refused, not stored as a document without chunks.</summary>
public sealed class RagBlankDocumentTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   \n\t\r\n  ")]
    public async Task ABlankDocument_IsRefusedBeforeAnythingIsStored(string content)
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var management = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 500,
            chunkerFactory: new DefaultChunkerFactory());
        var collection = await management.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Scans", "Scanned files", 2),
            cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ArgumentException>(async () => await management.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("scan", null, [], 3, "scan.pdf", "application/pdf", content),
            chunkingOptions: null,
            TestContext.Current.CancellationToken));

        Assert.Empty(await catalog.ListDocumentsAsync(collection.Id, "tenant-a", TestContext.Current.CancellationToken));
    }
}
