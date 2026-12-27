using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

/// <summary>Text longer than the ingestion limits is refused with a typed error before anything is stored or embedded.</summary>
public sealed class RagDocumentSizeLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(DefaultRagManagementService Service, InMemoryRagCatalogStore Catalog, TestVectorStore Vectors, RagCollectionRecord Collection)> BuildAsync(
        RagIngestionOptions options)
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 20,
            chunkerFactory: new DefaultChunkerFactory(),
            ingestionOptions: options);
        var collection = await service.CreateCollectionAsync(
            "tenant-a", new SaveRagCollectionCommand("Policies", "Company policies", 2), cancellationToken: Ct);
        return (service, catalog, vectors, collection);
    }

    private static SaveRagDocumentCommand Command(string content)
        => new("Report", null, [], 3, "report.txt", "text/plain", content);

    [Fact]
    public async Task ContentAboveTheCharacterLimit_IsRefusedWithoutACatalogRowOrVector()
    {
        var (service, catalog, vectors, collection) = await BuildAsync(new RagIngestionOptions { MaxContentCharacters = 100 });

        var error = await Assert.ThrowsAsync<RagDocumentTooLargeException>(async () =>
            await service.AddDocumentAsync(collection.Id, "tenant-a", Command(new string('a', 101)), Ct));

        Assert.Equal(100, error.Limit);
        Assert.Equal(101, error.Actual);
        Assert.Equal("rag_document_too_large", RagDocumentTooLargeException.Code);
        Assert.Empty(await catalog.ListDocumentsAsync(collection.Id, "tenant-a", Ct));
        Assert.Empty(vectors.Records);
    }

    [Fact]
    public async Task ContentAtTheCharacterLimit_IsAccepted()
    {
        var (service, _, _, collection) = await BuildAsync(new RagIngestionOptions { MaxContentCharacters = 100 });

        var document = await service.AddDocumentAsync(collection.Id, "tenant-a", Command(new string('a', 100)), Ct);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
    }

    [Fact]
    public async Task AnUpdateAboveTheCharacterLimit_IsRefusedAndKeepsTheStoredDocument()
    {
        var (service, catalog, _, collection) = await BuildAsync(new RagIngestionOptions { MaxContentCharacters = 100 });
        var document = await service.AddDocumentAsync(collection.Id, "tenant-a", Command("short text"), Ct);

        await Assert.ThrowsAsync<RagDocumentTooLargeException>(async () =>
            await service.UpdateDocumentAsync(document.Id, "tenant-a", Command(new string('b', 101)), Ct));

        var stored = await catalog.GetDocumentAsync(document.Id, "tenant-a", Ct);
        Assert.Equal("short text", stored!.Content);
        Assert.Equal(RagDocumentStatus.Ready, stored.Status);
    }

    [Fact]
    public async Task ADocumentThatChunksIntoTooManyChunks_EndsFailedBeforeAnyEmbedding()
    {
        var (service, catalog, vectors, collection) = await BuildAsync(new RagIngestionOptions { MaxChunksPerDocument = 2 });
        var content = string.Join("\n\n", Enumerable.Range(0, 40).Select(index => $"Paragraph number {index} with enough words to fill a chunk of its own, {new string('x', 200)}"));

        var error = await Assert.ThrowsAsync<RagDocumentTooLargeException>(async () =>
            await service.AddDocumentAsync(collection.Id, "tenant-a", Command(content), Ct));

        Assert.Equal("chunks", error.LimitName);
        Assert.Empty(vectors.Records);
        var stored = Assert.Single(await catalog.ListDocumentsAsync(collection.Id, "tenant-a", Ct));
        Assert.Equal(RagDocumentStatus.Failed, stored.Status);
        Assert.False(RagIngestionRunner.IsRetryable(error));
    }

    [Fact]
    public void TheLimitsComeFromTheIngestionConfiguration_AndFallBackOnInvalidValues()
    {
        var configured = RagIngestionOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Rag:Ingestion:MaxContentCharacters"] = "1000",
                ["Rag:Ingestion:MaxChunksPerDocument"] = "-4"
            })
            .Build());

        Assert.Equal(1000, configured.MaxContentCharacters);
        Assert.Equal(RagIngestionOptions.DefaultMaxChunksPerDocument, configured.MaxChunksPerDocument);
        Assert.Equal(4_000_000, new RagIngestionOptions().MaxContentCharacters);
    }
}
