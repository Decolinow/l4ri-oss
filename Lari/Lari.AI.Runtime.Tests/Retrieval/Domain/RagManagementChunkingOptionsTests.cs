using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// R4.1: the chunk-options-aware
/// <see cref="DefaultRagManagementService.AddDocumentAsync"/> overload resolves
/// the chunker through <see cref="IChunkerFactory"/> and honors the options'
/// token/overlap settings, while the legacy overload keeps using the injected
/// default chunker and defaults.
/// </summary>
public sealed class RagManagementChunkingOptionsTests
{
    [Fact]
    public async Task AddDocumentAsync_WithChunkingOptions_UsesFactoryChunkerWithOptions()
    {
        var recordingChunker = new RecordingChunker(["first chunk", "second chunk"]);
        var factory = new StubChunkerFactory(recordingChunker);
        var vectors = new TestVectorStore();
        var service = CreateService(
            vectors,
            new StubChunker([new TextChunk("default", 7)]),
            chunkerFactory: factory);

        var collection = await service.CreateCollectionAsync(
            "acme",
            new SaveRagCollectionCommand("Docs", null, 2),
            TestContext.Current.CancellationToken);
        var options = new ChunkingOptions
        {
            MaxTokensPerChunk = 40,
            OverlapTokens = 5
        };

        var document = await service.AddDocumentAsync(
            collection.Id,
            "acme",
            new SaveRagDocumentCommand(
                "Doc",
                null,
                [],
                3,
                "doc.txt",
                "text/plain",
                "some content"),
            options,
            TestContext.Current.CancellationToken);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        Assert.Equal(2, document.ChunkIds.Count);
        Assert.Same(options, factory.LastOptions);

        var call = Assert.Single(recordingChunker.Calls);
        Assert.Equal("some content", call.Text);
        Assert.Equal(40, call.MaxTokens);
        Assert.Equal(5, call.Overlap);
    }

    [Fact]
    public async Task AddDocumentAsync_WithoutOptions_KeepsUsingDefaultChunker()
    {
        var defaultChunker = new RecordingChunker(["default chunk"]);
        var vectors = new TestVectorStore();
        var service = CreateService(vectors, defaultChunker);

        var collection = await service.CreateCollectionAsync(
            "acme",
            new SaveRagCollectionCommand("Docs", null, 2),
            TestContext.Current.CancellationToken);
        var document = await service.AddDocumentAsync(
            collection.Id,
            "acme",
            new SaveRagDocumentCommand(
                "Doc",
                null,
                [],
                3,
                "doc.txt",
                "text/plain",
                "some content"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        var call = Assert.Single(defaultChunker.Calls);
        Assert.Equal(100, call.MaxTokens);
        Assert.Equal(50, call.Overlap);
    }

    [Fact]
    public async Task AddDocumentAsync_WithOptionsButNoFactory_Throws()
    {
        var vectors = new TestVectorStore();
        var service = CreateService(
            vectors,
            new StubChunker([new TextChunk("c", 4)]));

        var collection = await service.CreateCollectionAsync(
            "acme",
            new SaveRagCollectionCommand("Docs", null, 2),
            TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.AddDocumentAsync(
                collection.Id,
                "acme",
                new SaveRagDocumentCommand(
                    "Doc",
                    null,
                    [],
                    3,
                    "doc.txt",
                    "text/plain",
                    "some content"),
                new ChunkingOptions(),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AddDocumentAsync_SemanticStrategyWithoutGenerator_PropagatesAndLeavesNoRecord()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new StubChunker([new TextChunk("c", 4)]),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 100,
            graphDocumentStore: new FakeGraphDocumentStore(),
            chunkerFactory: new ThrowingChunkerFactory());

        var collection = await service.CreateCollectionAsync(
            "acme",
            new SaveRagCollectionCommand("Docs", null, 2),
            TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await service.AddDocumentAsync(
                collection.Id,
                "acme",
                new SaveRagDocumentCommand(
                    "Doc",
                    null,
                    [],
                    3,
                    "doc.txt",
                    "text/plain",
                    "some content"),
                new ChunkingOptions
                {
                    Strategy = ChunkingStrategyKind.SemanticSimilarity
                },
                TestContext.Current.CancellationToken));

        Assert.Empty(await catalog.ListDocumentsAsync(
            collection.Id,
            "acme",
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AddDocumentAsync_WithChunkingOptions_GivesTheChunkerTheEmbedderOfTheCollection()
    {
        var factory = new EmbedderRecordingChunkerFactory();
        var vectors = new TestVectorStore();
        var collectionEmbedder = new CapturingEmbeddingGenerator();
        var service = CreateService(
            vectors,
            new StubChunker([new TextChunk("default", 7)]),
            chunkerFactory: factory,
            ragServiceFactory: new ModuleRagServiceFactory(collectionEmbedder));
        var collection = await service.CreateCollectionAsync(
            "acme",
            new SaveRagCollectionCommand("Docs", null, 2),
            TestContext.Current.CancellationToken);

        var document = await service.AddDocumentAsync(
            collection.Id,
            "acme",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "some content"),
            new ChunkingOptions { Strategy = ChunkingStrategyKind.SemanticSimilarity },
            TestContext.Current.CancellationToken);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        Assert.Same(collectionEmbedder, factory.LastEmbedder);
        Assert.Equal("collection-module", factory.LastModuleName);
    }

    private static DefaultRagManagementService CreateService(
        TestVectorStore vectors,
        ITextChunker chunker,
        IChunkerFactory? chunkerFactory = null,
        IRagServiceFactory? ragServiceFactory = null)
        => new(
            new InMemoryRagCatalogStore(),
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            chunker,
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 100,
            graphDocumentStore: new FakeGraphDocumentStore(),
            chunkerFactory: chunkerFactory,
            ragServiceFactory: ragServiceFactory);

    private sealed class ModuleRagServiceFactory(IEmbeddingGenerator<string, Embedding<float>> embedder) : IRagServiceFactory
    {
        public IRagService Create(IVectorStore vectorStore) => new DefaultRagService(vectorStore, embedder);

        public ValueTask<IRagService> CreateAsync(
            IVectorStore vectorStore,
            string? tenantId,
            string? embeddingModuleName = null,
            CancellationToken cancellationToken = default)
            => new(new DefaultRagService(vectorStore, embedder, tenantId: tenantId, embeddingModuleName: "collection-module"));
    }

    private sealed class EmbedderRecordingChunkerFactory : IChunkerFactory
    {
        public IEmbeddingGenerator<string, Embedding<float>>? LastEmbedder { get; private set; }
        public string? LastModuleName { get; private set; }

        public ITextChunker Create(ChunkingOptions options, string? tenantId = null)
            => new RecordingChunker(["only chunk"]);

        public ITextChunker Create(
            ChunkingOptions options,
            string? tenantId,
            IEmbeddingGenerator<string, Embedding<float>>? embeddingGenerator,
            string? embeddingModuleName)
        {
            LastEmbedder = embeddingGenerator;
            LastModuleName = embeddingModuleName;
            return Create(options, tenantId);
        }
    }

    private sealed class StubChunkerFactory(ITextChunker chunker) : IChunkerFactory
    {
        public ChunkingOptions? LastOptions { get; private set; }
        public string? LastTenantId { get; private set; }

        public ITextChunker Create(ChunkingOptions options, string? tenantId = null)
        {
            LastOptions = options;
            LastTenantId = tenantId;
            return chunker;
        }
    }

    private sealed class ThrowingChunkerFactory : IChunkerFactory
    {
        public ITextChunker Create(ChunkingOptions options, string? tenantId = null)
            => throw new NotSupportedException(
                "SemanticSimilarity chunking requires an embedding generator.");
    }

    private sealed class RecordingChunker(IReadOnlyList<string> texts) : ITextChunker
    {
        public List<(string Text, int MaxTokens, int Overlap)> Calls { get; } = [];

        public Task<IEnumerable<TextChunk>> ChunkAsync(
            string text,
            int maxTokensPerChunk,
            int overlapTokens = 0,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((text, maxTokensPerChunk, overlapTokens));
            return Task.FromResult<IEnumerable<TextChunk>>(
                texts.Select(t => new TextChunk(t, t.Length / 4)));
        }
    }
}
