using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// A collection created with a size that differs from the embedding model's output is refused before the vector store is called, with
/// an error that names the model, the collection and both sizes, the way memory already does.
/// </summary>
public sealed class RagEmbeddingDimensionTests
{
    private static async Task<(DefaultRagManagementService Service, TestVectorStore Vectors, RagCollectionRecord Collection)> BuildAsync(int collectionDimensions, string? defaultModule = null)
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var embeddings = new CapturingEmbeddingGenerator(); // returns 2-dimensional vectors
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, embeddings),
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: collectionDimensions,
            maxTokensPerChunk: 20,
            ragServiceFactory: new DefaultRagServiceFactory(embeddings, defaultEmbeddingModuleName: defaultModule));
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Policies", "Company policies", collectionDimensions),
            cancellationToken: TestContext.Current.CancellationToken);
        return (service, vectors, collection);
    }

    [Fact]
    public async Task AnAddedDocument_FailsWithBothSizesNamed_AndNothingReachesTheVectorStore()
    {
        var (service, vectors, collection) = await BuildAsync(3);

        var exception = await Assert.ThrowsAsync<EmbeddingDimensionMismatchException>(async () =>
            await service.AddDocumentAsync(
                collection.Id,
                "tenant-a",
                new SaveRagDocumentCommand("Refund policy", null, [], 5, "refunds.md", "text/markdown", "Customers can request a refund."),
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(3, exception.ExpectedDimensions);
        Assert.Equal(2, exception.ActualDimensions);
        Assert.Contains("returned 2 dimensions", exception.Message);
        Assert.Contains("collection 'Policies' expects 3", exception.Message);
        Assert.Contains("host embedding generator", exception.Message);
        Assert.Empty(vectors.Records);
    }

    [Fact]
    public async Task ACollectionThatPinsNoModule_NamesTheConfiguredDefaultModule()
    {
        var (service, vectors, collection) = await BuildAsync(3, defaultModule: "aws-bedrock");

        var exception = await Assert.ThrowsAsync<EmbeddingDimensionMismatchException>(async () =>
            await service.AddDocumentAsync(
                collection.Id,
                "tenant-a",
                new SaveRagDocumentCommand("Refund policy", null, [], 5, "refunds.md", "text/markdown", "Customers can request a refund."),
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("'aws-bedrock", exception.Message);
        Assert.DoesNotContain("host embedding generator", exception.Message);
        Assert.Empty(vectors.Records);
    }

    [Fact]
    public async Task AMatchingSize_IngestsAsBefore()
    {
        var (service, vectors, collection) = await BuildAsync(2);

        var document = await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Refund policy", null, [], 5, "refunds.md", "text/markdown", "Customers can request a refund."),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        Assert.Single(vectors.Records);
    }
}
