using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>A collection that pins no embedding module keeps the embedder of its first ingestion; another one is refused.</summary>
public sealed class RagEmbeddingIdentityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(DefaultRagManagementService Service, SwitchingFactory Factory, TestVectorStore Vectors, RagCollectionRecord Collection, InMemoryRagCatalogStore Catalog)> BuildAsync()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var factory = new SwitchingFactory(vectors, "model-a");
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            factory.Current,
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 500,
            ragServiceFactory: factory,
            chunkerFactory: new DefaultChunkerFactory());
        var collection = await service.CreateCollectionAsync(
            "tenant-a", new SaveRagCollectionCommand("Policies", "Company policies", 2), cancellationToken: Ct);
        return (service, factory, vectors, collection, catalog);
    }

    private static SaveRagDocumentCommand Command(string content)
        => new("Refunds", null, [], 3, "refunds.md", "text/markdown", content);

    [Fact]
    public async Task TheFirstIngestionRecordsTheEmbedder_AndEveryChunkCarriesItsModel()
    {
        var (service, _, vectors, collection, catalog) = await BuildAsync();

        await service.AddDocumentAsync(collection.Id, "tenant-a", Command("Customers can request a refund."), Ct);

        var stored = await catalog.GetCollectionAsync(collection.Id, "tenant-a", Ct);
        Assert.Equal("host", stored!.ResolvedEmbeddingModule);
        Assert.Equal("model-a", stored.ResolvedEmbeddingModel);
        Assert.All(vectors.Records, record => Assert.Equal("model-a", record.Metadata![RagMetadataKeys.EmbeddingModel]));
    }

    [Fact]
    public async Task AnotherEmbedderWithTheSameDimensions_IsRefusedForIngestionAndSearch()
    {
        var (service, factory, _, collection, _) = await BuildAsync();
        await service.AddDocumentAsync(collection.Id, "tenant-a", Command("Customers can request a refund."), Ct);
        factory.Use("model-b");

        await Assert.ThrowsAsync<RagEmbeddingChangeRefusedException>(async () =>
            await service.AddDocumentAsync(collection.Id, "tenant-a", Command("Another policy text."), Ct));
        await Assert.ThrowsAsync<RagEmbeddingChangeRefusedException>(async () =>
            await service.SearchAsync(collection.Id, "tenant-a", "refund", limit: 3, cancellationToken: Ct));

        factory.Use("model-a");
        var results = await service.SearchAsync(collection.Id, "tenant-a", "refund", limit: 3, cancellationToken: Ct);
        Assert.NotNull(results);
    }

    [Fact]
    public async Task AnEmptyCollection_TakesAnotherEmbedderFreely_AndRecordsIt()
    {
        var (service, factory, _, collection, catalog) = await BuildAsync();
        var first = await service.AddDocumentAsync(collection.Id, "tenant-a", Command("Customers can request a refund."), Ct);
        await service.DeleteDocumentAsync(first.Id, "tenant-a", Ct);
        factory.Use("model-b");

        var second = await service.AddDocumentAsync(collection.Id, "tenant-a", Command("Another policy text."), Ct);

        Assert.Equal(RagDocumentStatus.Ready, second.Status);
        var stored = await catalog.GetCollectionAsync(collection.Id, "tenant-a", Ct);
        Assert.Equal("model-b", stored!.ResolvedEmbeddingModel);
    }

    private sealed class SwitchingFactory(TestVectorStore vectors, string model) : IRagServiceFactory
    {
        public DefaultRagService Current { get; private set; } = new(vectors, new NamedGenerator(model));

        public void Use(string model) => Current = new DefaultRagService(vectors, new NamedGenerator(model));

        public IRagService Create(IVectorStore vectorStore) => Current;

        public ValueTask<IRagService> CreateAsync(
            IVectorStore vectorStore, string? tenantId, string? embeddingModuleName = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IRagService>(Current);
    }

    private sealed class NamedGenerator(string model) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public void Dispose() { }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList()));

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(EmbeddingGeneratorMetadata) ? new EmbeddingGeneratorMetadata("test", null, model) : null;
    }
}
