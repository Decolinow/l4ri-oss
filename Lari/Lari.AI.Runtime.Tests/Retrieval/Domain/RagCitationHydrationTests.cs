using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Fusion;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>A chunk that only the keyword or the graph source found is cited with its page and the title of its document.</summary>
[Collection(Lari.AI.Runtime.Tests.Agents.Execution.Domain.RuntimeTelemetryCollection.Name)]
public sealed class RagCitationHydrationTests
{
    private const string Tenant = "tenant-a";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(DefaultRagManagementService Service, RagCollectionRecord Collection, RagDocumentRecord Document, TestVectorStore Vectors)> BuildAsync(
        HybridSearchConfig config,
        Func<RagDocumentRecord, IReadOnlyList<RankedResult>> found,
        bool useGraph)
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var now = DateTimeOffset.UtcNow;
        var collection = new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            Name = "Docs",
            Description = string.Empty,
            VectorStoreName = "docs-tenant-a",
            EmbeddingDimensions = 2,
            IsEnabled = true,
            HybridConfig = config,
            CreatedAt = now,
            UpdatedAt = now
        };
        await catalog.UpsertCollectionAsync(collection, Ct);
        var holder = new SparseSource(found);
        var chunker = new StubChunker(
        [
            new TextChunk("First page text.", 4, new Dictionary<string, object> { ["charStart"] = 0, ["charEnd"] = 20 }),
            new TextChunk("Second page text about access review.", 8, new Dictionary<string, object> { ["charStart"] = 60, ["charEnd"] = 90 })
        ]);
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            chunker,
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 100,
            graphDocumentStore: new FakeGraphDocumentStore(),
            keywordBackend: useGraph ? null : holder,
            graphBackend: useGraph ? holder : null,
            hybridComponentFactory: new Factory());
        var pages = new[] { new SourceSpan(1, 0, 50), new SourceSpan(2, 50, 100) };
        var document = await service.AddDocumentAsync(
            collection.Id,
            Tenant,
            new SaveRagDocumentCommand(
                "Access review policy", null, [], 3, "policy.pdf", "application/pdf",
                new string('x', 100), PageSpans: pages),
            Ct);
        holder.Document = document;
        // The read-back of the ingestion is not what these tests count.
        vectors.PointReads.Clear();
        return (service, collection, document, vectors);
    }

    [Fact]
    public async Task AKeywordOnlyHit_IsCitedWithThePageOfItsChunkAndTheDocumentTitle()
    {
        var (service, collection, document, vectors) = await BuildAsync(
            new HybridSearchConfig { VectorEnabled = false, KeywordEnabled = true },
            doc => [Sparse(doc, 1, "keyword")],
            useGraph: false);

        var results = await service.SearchAsync(collection.Id, Tenant, "access review", limit: 3, cancellationToken: Ct);

        var hit = Assert.Single(results);
        Assert.Equal("Access review policy", hit.Metadata[RagMetadataKeys.Title]);
        Assert.Equal("policy.pdf", hit.Metadata[RagMetadataKeys.FileName]);
        Assert.Equal(2, Convert.ToInt32(hit.Metadata[RagMetadataKeys.PageStart]));
        Assert.Equal(2, Convert.ToInt32(hit.Metadata[RagMetadataKeys.PageEnd]));
        Assert.Equal(document.ChunkIds[1], Assert.Single(Assert.Single(vectors.PointReads)));
    }

    [Fact]
    public async Task AGraphOnlyHit_IsCitedWithTheTitleOfItsDocument()
    {
        var (service, collection, _, _) = await BuildAsync(
            new HybridSearchConfig { VectorEnabled = false, GraphEnabled = true },
            doc => [Sparse(doc, 0, "graph", sectionPath: string.Empty)],
            useGraph: true);

        var results = await service.SearchAsync(collection.Id, Tenant, "access review", limit: 3, cancellationToken: Ct);

        var hit = Assert.Single(results);
        Assert.Equal("Access review policy", hit.Metadata[RagMetadataKeys.Title]);
        Assert.Equal(1, Convert.ToInt32(hit.Metadata[RagMetadataKeys.PageStart]));
    }

    [Fact]
    public async Task AHitThatAlreadyCarriesItsCitation_IsNotReadAgain()
    {
        var (service, collection, document, vectors) = await BuildAsync(
            new HybridSearchConfig { VectorEnabled = false, KeywordEnabled = true },
            doc =>
            [
                Sparse(doc, 1, "keyword") with
                {
                    Metadata = new Dictionary<string, object>
                    {
                        [RagMetadataKeys.DocumentId] = doc.Id.ToString(),
                        [RagMetadataKeys.ChunkIndex] = 1,
                        [RagMetadataKeys.Title] = "Kept title",
                        [RagMetadataKeys.PageStart] = 7
                    }
                }
            ],
            useGraph: false);

        var results = await service.SearchAsync(collection.Id, Tenant, "access review", limit: 3, cancellationToken: Ct);

        var hit = Assert.Single(results);
        Assert.Equal("Kept title", hit.Metadata[RagMetadataKeys.Title]);
        Assert.Equal(7, Convert.ToInt32(hit.Metadata[RagMetadataKeys.PageStart]));
        Assert.Empty(vectors.PointReads);
        Assert.NotNull(document);
    }

    private static RankedResult Sparse(RagDocumentRecord document, int chunkIndex, string strategy, string? sectionPath = null)
    {
        var metadata = new Dictionary<string, object>
        {
            [RagMetadataKeys.DocumentId] = document.Id.ToString(),
            [RagMetadataKeys.ChunkIndex] = chunkIndex
        };
        if (sectionPath is not null)
        {
            metadata[RagMetadataKeys.SectionPath] = sectionPath;
        }

        return new RankedResult($"{document.Id}-{chunkIndex}", "Second page text about access review.", 1.0, strategy, metadata);
    }

    private sealed class SparseSource(Func<RagDocumentRecord, IReadOnlyList<RankedResult>> found)
        : IKeywordRetrievalBackend, IGraphRetrievalBackend
    {
        public RagDocumentRecord? Document { get; set; }

        public Task IndexAsync(string collectionName, string chunkId, string content, IDictionary<string, object>? metadata = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<RankedResult>> SearchAsync(string collectionName, string query, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult(found(Document!));

        public Task<IReadOnlyList<RankedResult>> SearchAsync(string tenantId, string query, int limit, Guid? collectionId = null, CancellationToken cancellationToken = default)
            => Task.FromResult(found(Document!));
    }

    private sealed class Factory : IHybridRetrievalComponentFactory
    {
        public IFusionStrategy CreateFusion(HybridSearchConfig config) => new ReciprocalRankFusion(config.RrfK);

        public IReranker? CreateReranker(HybridSearchConfig config) => null;
    }
}
