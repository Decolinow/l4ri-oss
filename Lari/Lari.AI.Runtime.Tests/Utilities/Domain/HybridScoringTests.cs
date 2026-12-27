using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

/// <summary>
/// Tests for G10: 4-term hybrid scoring formula.
/// score = (vector × 0.50) + (importance × 0.15) + (lexical × 0.10) + (graph × 0.25)
/// </summary>
public sealed class HybridScoringTests
{
    [Fact]
    public async Task EnrichWithGraphScores_WhenGraphEnabled_AppliesFourTermFormula()
    {
        // Arrange
        var tenantId = "test-tenant";
        var query = "Microsoft Azure pricing";
        var collectionId = Guid.NewGuid();

        var catalog = new FakeRagCatalogStore();
        var vectorStore = new FakeVectorStore();
        var ragService = new FakeRagService();
        var chunker = new FakeTextChunker();
        var graphStore = new FakeGraphDocumentStoreWithEntities();
        var entityExtractor = new FakeEntityExtractorWithEntities();

        var collection = new RagCollectionRecord
        {
            Id = collectionId,
            TenantId = tenantId,
            Name = "test-collection",
            Description = "Test Collection",
            VectorStoreName = "test-vector-store",
            IsEnabled = true,
            HybridConfig = new HybridSearchConfig
            {
                VectorEnabled = true,
                KeywordEnabled = false,
                GraphEnabled = true,
                MaxResults = 10
            },
            QueryLogEnabled = false
        };

        await catalog.UpsertCollectionAsync(collection, CancellationToken.None);

        var service = new DefaultRagManagementService(
            catalog,
            vectorStore,
            ragService,
            chunker,
            defaultEmbeddingDimensions: 1536,
            maxTokensPerChunk: 500,
            graphDocumentStore: graphStore,
            entityExtractor: entityExtractor,
            logger: NullLogger<DefaultRagManagementService>.Instance);

        // Act
        var results = await service.SearchAsync(
            collectionId,
            tenantId,
            query,
            limit: 5,
            cancellationToken: CancellationToken.None);

        // Assert
        Assert.NotEmpty(results);
        var result = results[0];

        // Verify that graph score is present in metadata
        Assert.True(result.Metadata.ContainsKey("graphScore"));
        var graphScore = Convert.ToDouble(result.Metadata["graphScore"]);

        // Verify that hybrid score is present
        Assert.True(result.Metadata.ContainsKey("hybridScore"));
        var hybridScore = Convert.ToDouble(result.Metadata["hybridScore"]);

        // Verify that vector similarity is preserved
        Assert.True(result.Metadata.ContainsKey("vectorSimilarity"));

        // Graph score should be > 0 since query entities match chunk entities
        Assert.True(graphScore > 0, "Graph score should be greater than 0");

        // Hybrid score should be different from vector similarity (due to graph term)
        var vectorSimilarity = Convert.ToDouble(result.Metadata["vectorSimilarity"]);
        Assert.NotEqual(vectorSimilarity, hybridScore);
    }

    [Fact]
    public async Task EnrichWithGraphScores_WhenTheQueryHasNoEntities_StaysOnTheSameScaleAsWhenItHasThem()
    {
        var tenantId = "test-tenant";
        var collectionId = Guid.NewGuid();
        var catalog = new FakeRagCatalogStore();
        await catalog.UpsertCollectionAsync(
            new RagCollectionRecord
            {
                Id = collectionId,
                TenantId = tenantId,
                Name = "test-collection",
                Description = "Test Collection",
                VectorStoreName = "test-vector-store",
                IsEnabled = true,
                HybridConfig = new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, MaxResults = 10, MinScore = 0.7 },
                QueryLogEnabled = false
            },
            CancellationToken.None);
        var service = new DefaultRagManagementService(
            catalog,
            new FakeVectorStore(),
            new FakeRagService(),
            new FakeTextChunker(),
            defaultEmbeddingDimensions: 1536,
            maxTokensPerChunk: 500,
            graphDocumentStore: new FakeGraphDocumentStoreWithEntities(),
            entityExtractor: new FakeEntityExtractorWithEntities(),
            logger: NullLogger<DefaultRagManagementService>.Instance);

        // No entity in the query: the passage is scored by the same four-term formula (graph term 0), so a floor of 0.7 judges
        // 0.5 x 0.85 + 0.15 x 0.75 + lexical term, not the plain 0.85 similarity that an unscored list would have kept.
        var withoutEntities = await service.SearchCollectionWithSummaryAsync(
            "test-collection", tenantId, "unrelated words", 5, cancellationToken: CancellationToken.None);
        var withEntities = await service.SearchCollectionWithSummaryAsync(
            "test-collection", tenantId, "Microsoft Azure pricing", 5, cancellationToken: CancellationToken.None);

        Assert.Empty(withoutEntities.Results);
        Assert.Equal(1, withoutEntities.Summary.RemovedByScoreFloor);
        Assert.False(withoutEntities.Summary.ScoreFloorSkipped);
        Assert.NotEmpty(withEntities.Results);
        Assert.All(withEntities.Results, result => Assert.True(Convert.ToDouble(result.Metadata["hybridScore"]) <= 1.0));
    }

    [Fact]
    public async Task EnrichWithGraphScores_WhenGraphDisabled_UsesThreeTermFormula()
    {
        // Arrange
        var tenantId = "test-tenant";
        var query = "Microsoft Azure pricing";
        var collectionId = Guid.NewGuid();

        var catalog = new FakeRagCatalogStore();
        var vectorStore = new FakeVectorStore();
        var ragService = new FakeRagService();
        var chunker = new FakeTextChunker();
        var graphStore = new FakeGraphDocumentStoreWithEntities();
        var entityExtractor = new FakeEntityExtractorWithEntities();

        var collection = new RagCollectionRecord
        {
            Id = collectionId,
            TenantId = tenantId,
            Name = "test-collection",
            Description = "Test Collection",
            VectorStoreName = "test-vector-store",
            IsEnabled = true,
            HybridConfig = new HybridSearchConfig
            {
                VectorEnabled = true,
                KeywordEnabled = false,
                GraphEnabled = false, // Graph disabled
                MaxResults = 10
            },
            QueryLogEnabled = false
        };

        await catalog.UpsertCollectionAsync(collection, CancellationToken.None);

        var service = new DefaultRagManagementService(
            catalog,
            vectorStore,
            ragService,
            chunker,
            defaultEmbeddingDimensions: 1536,
            maxTokensPerChunk: 500,
            graphDocumentStore: graphStore,
            entityExtractor: entityExtractor,
            logger: NullLogger<DefaultRagManagementService>.Instance);

        // Act
        var results = await service.SearchAsync(
            collectionId,
            tenantId,
            query,
            limit: 5,
            cancellationToken: CancellationToken.None);

        // Assert
        Assert.NotEmpty(results);
        var result = results[0];

        // When graph is disabled, graphScore should not be in metadata
        Assert.False(result.Metadata.ContainsKey("graphScore"));
        Assert.False(result.Metadata.ContainsKey("hybridScore"));
    }

    [Fact]
    public async Task EnrichWithGraphScores_D8_HeadingMatchRatio_IncludesSectionPathInLexicalScore()
    {
        // Arrange
        var tenantId = "test-tenant";
        var query = "pricing Azure";
        var collectionId = Guid.NewGuid();

        var catalog = new FakeRagCatalogStore();
        var vectorStore = new FakeVectorStore();
        var ragService = new FakeRagServiceWithSectionPath();
        var chunker = new FakeTextChunker();
        var graphStore = new FakeGraphDocumentStoreWithEntities();
        var entityExtractor = new FakeEntityExtractorWithEntities();

        var collection = new RagCollectionRecord
        {
            Id = collectionId,
            TenantId = tenantId,
            Name = "test-collection",
            Description = "Test Collection",
            VectorStoreName = "test-vector-store",
            IsEnabled = true,
            HybridConfig = new HybridSearchConfig
            {
                VectorEnabled = true,
                KeywordEnabled = false,
                GraphEnabled = true,
                MaxResults = 10
            },
            QueryLogEnabled = false
        };

        await catalog.UpsertCollectionAsync(collection, CancellationToken.None);

        var service = new DefaultRagManagementService(
            catalog,
            vectorStore,
            ragService,
            chunker,
            defaultEmbeddingDimensions: 1536,
            maxTokensPerChunk: 500,
            graphDocumentStore: graphStore,
            entityExtractor: entityExtractor,
            logger: NullLogger<DefaultRagManagementService>.Instance);

        // Act
        var results = await service.SearchAsync(
            collectionId,
            tenantId,
            query,
            limit: 5,
            cancellationToken: CancellationToken.None);

        // Assert
        Assert.NotEmpty(results);
        var result = results[0];

        // D8: Verify that lexical score includes heading match ratio
        // The section path contains "pricing" which matches the query
        Assert.True(result.Metadata.ContainsKey("lexicalScore"));
        var lexicalScore = Convert.ToDouble(result.Metadata["lexicalScore"]);

        // Lexical score should be > 0 because section path contains "pricing"
        Assert.True(lexicalScore > 0, "Lexical score should include heading match ratio");
    }

    private sealed class FakeRagServiceWithSectionPath : IRagService
    {
        public Task IngestAsync(string collectionName, IEnumerable<RagDocument> documents, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<RagQueryResult>> SearchAsync(string collectionName, string query, int limit = 5, CancellationToken cancellationToken = default)
        {
            var results = new List<RagQueryResult>
            {
                new RagQueryResult(
                    "Azure pricing information for cloud services.",
                    0.85,
                    new Dictionary<string, object>
                    {
                        [RagMetadataKeys.DocumentId] = "doc-1",
                        [RagMetadataKeys.ChunkIndex] = 0,
                        [RagMetadataKeys.Importance] = 4,
                        [RagMetadataKeys.SectionPath] = "Products > Azure > Pricing",
                        ["vectorSimilarity"] = 0.85
                    })
            };
            return Task.FromResult<IReadOnlyList<RagQueryResult>>(results);
        }

        public Task<IReadOnlyList<RagQueryResult>> SearchAsync(string collectionName, string query, IDictionary<string, object> filter, int limit = 5, CancellationToken cancellationToken = default)
            => SearchAsync(collectionName, query, limit, cancellationToken);
    }

    private sealed class FakeRagCatalogStore : IRagCatalogStore
    {
        private readonly Dictionary<Guid, RagCollectionRecord> _collections = new();

        public ValueTask UpsertCollectionAsync(RagCollectionRecord collection, CancellationToken cancellationToken = default)
        {
            _collections[collection.Id] = collection;
            return ValueTask.CompletedTask;
        }

        public ValueTask<RagCollectionRecord?> GetCollectionAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
        {
            _collections.TryGetValue(id, out var collection);
            return ValueTask.FromResult<RagCollectionRecord?>(collection);
        }

        public ValueTask<IReadOnlyList<RagCollectionRecord>> ListCollectionsAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<IReadOnlyList<RagCollectionRecord>>(_collections.Values.ToList());
        }

        public ValueTask<bool> DeleteCollectionAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
        {
            _collections.Remove(id);
            return ValueTask.FromResult(true);
        }

        public ValueTask UpsertDocumentAsync(RagDocumentRecord document, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask<RagDocumentRecord?> GetDocumentAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<RagDocumentRecord?>(null);

        public ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsAsync(Guid collectionId, string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<RagDocumentRecord>>(Array.Empty<RagDocumentRecord>());

        public ValueTask<bool> DeleteDocumentAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(true);
    }

    private sealed class FakeVectorStore : IVectorStore
    {
        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task CreateCollectionAsync(string collectionName, int embeddingDimensions, VectorDistance distanceMetric = VectorDistance.Cosine, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
        {
            var results = new List<VectorSearchResult>
            {
                new VectorSearchResult(
                    "doc-1-0",
                    0.85,
                    new Dictionary<string, object>
                    {
                        [RagMetadataKeys.Content] = "Microsoft Azure is a cloud computing service created by Microsoft.",
                        [RagMetadataKeys.DocumentId] = "doc-1",
                        [RagMetadataKeys.ChunkIndex] = 0,
                        [RagMetadataKeys.Importance] = 4
                    })
            };
            return Task.FromResult<IReadOnlyList<VectorSearchResult>>(results);
        }

        public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FakeRagService : IRagService
    {
        public Task IngestAsync(string collectionName, IEnumerable<RagDocument> documents, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<RagQueryResult>> SearchAsync(string collectionName, string query, int limit = 5, CancellationToken cancellationToken = default)
        {
            var results = new List<RagQueryResult>
            {
                new RagQueryResult(
                    "Microsoft Azure is a cloud computing service created by Microsoft.",
                    0.85,
                    new Dictionary<string, object>
                    {
                        [RagMetadataKeys.DocumentId] = "doc-1",
                        [RagMetadataKeys.ChunkIndex] = 0,
                        [RagMetadataKeys.Importance] = 4,
                        ["vectorSimilarity"] = 0.85
                    })
            };
            return Task.FromResult<IReadOnlyList<RagQueryResult>>(results);
        }

        public Task<IReadOnlyList<RagQueryResult>> SearchAsync(string collectionName, string query, IDictionary<string, object> filter, int limit = 5, CancellationToken cancellationToken = default)
            => SearchAsync(collectionName, query, limit, cancellationToken);
    }

    private sealed class FakeTextChunker : ITextChunker
    {
        public Task<IEnumerable<TextChunk>> ChunkAsync(string text, int maxTokensPerChunk, int overlapTokens = 0, CancellationToken cancellationToken = default)
        {
            var chunks = new List<TextChunk>
            {
                new TextChunk(text, text.Split(' ').Length, new Dictionary<string, object>())
            };
            return Task.FromResult<IEnumerable<TextChunk>>(chunks);
        }
    }

    private sealed class FakeGraphDocumentStoreWithEntities : IGraphDocumentStore
    {
        public Lari.AI.Core.Modules.Domain.ModuleCategory? RequiredCategory => null;

        public Task IndexDocumentAsync(GraphDocument document, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<GraphChunk>> SearchAsync(string tenantId, string query, int limit = 10, Guid? collectionId = null, CancellationToken cancellationToken = default)
        {
            // Return a chunk with entities that match the query
            var chunks = new List<GraphChunk>
            {
                new GraphChunk(
                    "doc-1-0",
                    0,
                    "Microsoft Azure is a cloud computing service created by Microsoft.",
                    "Introduction",
                    "paragraph",
                    new List<GraphEntity>
                    {
                        new GraphEntity("entity-microsoft", "Microsoft", "Organization", "microsoft"),
                        new GraphEntity("entity-azure", "Azure", "Product", "azure")
                    })
            };
            return Task.FromResult<IReadOnlyList<GraphChunk>>(chunks);
        }

        public Task<IReadOnlyList<GraphEntity>> GetChunkEntitiesAsync(string tenantId, string chunkId, CancellationToken cancellationToken = default)
        {
            // Return entities for the specific chunk ID
            if (chunkId == "doc-1-0")
            {
                var entities = new List<GraphEntity>
                {
                    new GraphEntity("entity-microsoft", "Microsoft", "Organization", "microsoft"),
                    new GraphEntity("entity-azure", "Azure", "Product", "azure")
                };
                return Task.FromResult<IReadOnlyList<GraphEntity>>(entities);
            }
            return Task.FromResult<IReadOnlyList<GraphEntity>>([]);
        }
    }

    private sealed class FakeEntityExtractorWithEntities : IEntityExtractor
    {
        public string Name => "fake";

        public Task<IReadOnlyList<GraphEntity>> ExtractAsync(string content, CancellationToken cancellationToken = default)
        {
            // Extract entities from query
            var entities = new List<GraphEntity>();
            if (content.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
            {
                entities.Add(new GraphEntity("entity-microsoft", "Microsoft", "Organization", "microsoft"));
            }
            if (content.Contains("Azure", StringComparison.OrdinalIgnoreCase))
            {
                entities.Add(new GraphEntity("entity-azure", "Azure", "Product", "azure"));
            }
            return Task.FromResult<IReadOnlyList<GraphEntity>>(entities);
        }
    }
}
