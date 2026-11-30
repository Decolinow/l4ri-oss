using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// document graph ingestion. Verifies the
/// runtime builds a <see cref="GraphDocument"/> from enriched chunks and that
/// graph store writes are best-effort (log-and-swallow); entity extraction failures fail the ingestion.
/// </summary>
public sealed class RagGraphIngestionTests
{
    [Fact]
    public async Task AddDocument_IndexesGraphDocumentWithEnrichedChunksInOrder()
    {
        var graph = new FakeGraphDocumentStore();
        var service = CreateService(graph, chunks:
        [
            Chunk("First refund paragraph", "Policies > Refunds", ["paragraph"]),
            Chunk("Second refund paragraph", "Policies > Refunds", ["paragraph", "quote"]),
            Chunk("Unrelated note", null, ["paragraph"])
        ]);

        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);
        var document = await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand(
                "Policy handbook",
                "Company policies",
                ["finance"],
                4,
                "policies.md",
                "text/markdown",
                "content"), cancellationToken: TestContext.Current.CancellationToken);

        var indexed = Assert.Single(graph.Indexed);
        Assert.Equal(document.Id, indexed.Id);
        Assert.Equal("tenant-a", indexed.TenantId);
        Assert.Equal("Policy handbook", indexed.Title);
        Assert.Equal("policies.md", indexed.FileName);
        Assert.Equal(3, indexed.Chunks.Count);
        Assert.Equal($"{document.Id}-0", indexed.Chunks[0].Id);
        Assert.Equal(0, indexed.Chunks[0].ChunkIndex);
        Assert.Equal("First refund paragraph", indexed.Chunks[0].Content);
        Assert.Equal("Policies > Refunds", indexed.Chunks[0].SectionPath);
        Assert.Equal("paragraph", indexed.Chunks[0].BlockType);
        Assert.Equal($"{document.Id}-1", indexed.Chunks[1].Id);
        Assert.Equal(1, indexed.Chunks[1].ChunkIndex);
        Assert.Equal("paragraph, quote", indexed.Chunks[1].BlockType);
        Assert.Equal($"{document.Id}-2", indexed.Chunks[2].Id);
        Assert.Equal(2, indexed.Chunks[2].ChunkIndex);
        Assert.Null(indexed.Chunks[2].SectionPath);
        Assert.Null(indexed.Chunks[0].Entities);
    }

    [Fact]
    public async Task AddDocument_ExtractsEntitiesPerChunkWhenExtractorConfigured()
    {
        var graph = new FakeGraphDocumentStore();
        var extractor = new StubEntityExtractor();
        var service = CreateService(graph, entityExtractor: extractor, chunks:
        [
            Chunk("Microsoft is in Seattle", null, ["paragraph"]),
            Chunk("Apple makes iPhones", null, ["paragraph"])
        ]);

        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);
        await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand(
                "Companies",
                null,
                [],
                3,
                "companies.md",
                "text/markdown",
                "content"), cancellationToken: TestContext.Current.CancellationToken);

        var indexed = Assert.Single(graph.Indexed);
        Assert.Equal(2, indexed.Chunks.Count);
        Assert.Equal(["Microsoft", "Seattle"], indexed.Chunks[0].Entities!.Select(e => e.Name));
        Assert.Equal(["Apple", "iPhone"], indexed.Chunks[1].Entities!.Select(e => e.Name));
        Assert.Equal(2, extractor.CallCount);
    }

    [Fact]
    public async Task AddDocument_ExtractsEntitiesWithBoundedConcurrency()
    {
        var graph = new FakeGraphDocumentStore();
        var extractor = new ConcurrencyTrackingEntityExtractor();
        var chunks = Enumerable.Range(0, 40).Select(index => Chunk($"Chunk number {index}", null, ["paragraph"])).ToArray();
        var service = CreateService(graph, entityExtractor: extractor, chunks: chunks);
        var collection = await CreateGraphCollectionAsync(service);

        await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "content"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.InRange(extractor.MaxConcurrency, 2, 4);
        Assert.Equal(40, extractor.CallCount);
        var indexed = Assert.Single(graph.Indexed);
        Assert.Equal(Enumerable.Range(0, 40), indexed.Chunks.Select(chunk => chunk.ChunkIndex));
        Assert.Equal(
            chunks.Select(chunk => chunk.Content),
            indexed.Chunks.Select(chunk => chunk.Content));
        Assert.All(indexed.Chunks, chunk => Assert.Equal(chunk.Content, Assert.Single(chunk.Entities!).Name));
    }

    [Fact]
    public async Task AddDocument_ParallelExtraction_KeepsUsageAttribution()
    {
        var graph = new FakeGraphDocumentStore();
        var extractor = new ConcurrencyTrackingEntityExtractor();
        var chunks = Enumerable.Range(0, 12).Select(index => Chunk($"Chunk number {index}", null, ["paragraph"])).ToArray();
        var service = CreateService(graph, entityExtractor: extractor, chunks: chunks);
        var collection = await CreateGraphCollectionAsync(service);

        await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "content"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(12, extractor.Attributions.Count);
        Assert.All(extractor.Attributions, attribution =>
        {
            Assert.NotNull(attribution);
            Assert.Equal("tenant-a", attribution.TenantId);
            Assert.Equal("rag", attribution.ModuleName);
            Assert.Equal(collection.Name, attribution.Collection);
        });
    }

    [Fact]
    public async Task AddDocument_IndexesKeywordChunksWithBoundedConcurrency()
    {
        var keyword = new ConcurrencyTrackingKeywordBackend();
        var chunks = Enumerable.Range(0, 40).Select(index => Chunk($"Chunk number {index}", null, ["paragraph"])).ToArray();
        var service = CreateService(new FakeGraphDocumentStore(), chunks: chunks, keywordBackend: keyword);
        var collection = await CreateGraphCollectionAsync(service);

        await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "content"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(40, keyword.IndexedCount);
        Assert.InRange(keyword.MaxConcurrency, 2, 4);
    }

    [Fact]
    public async Task AddDocument_ExtractorFailure_KeepsDocumentReadyWithGraphWarning()
    {
        var graph = new FakeGraphDocumentStore();
        var vectors = new TestVectorStore();
        var catalog = new InMemoryRagCatalogStore();
        var service = CreateService(
            graph,
            vectors,
            entityExtractor: new ThrowingEntityExtractor(),
            chunks: [Chunk("Some content", null, ["paragraph"])],
            catalog: catalog);
        var collection = await CreateGraphCollectionAsync(service);

        var document = await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "Some content"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        Assert.Null(document.Error);
        Assert.Equal(RagIngestionRunner.GraphIncompleteWarning, document.Warning);
        Assert.Empty(vectors.DeletedFilters);
        var stored = Assert.Single(await catalog.ListDocumentsAsync(
            collection.Id, "tenant-a", TestContext.Current.CancellationToken));
        Assert.Equal(RagDocumentStatus.Ready, stored.Status);
        Assert.Equal(RagIngestionRunner.GraphIncompleteWarning, stored.Warning);
        // The chunks are still written to the graph, only without entities.
        var indexed = Assert.Single(graph.Indexed);
        Assert.Null(indexed.Chunks[0].Entities);
    }

    [Fact]
    public async Task AddDocument_ExtractorFailure_WithStrictOption_FailsIngestionAndCleansUpChunks()
    {
        var graph = new FakeGraphDocumentStore();
        var vectors = new TestVectorStore();
        var catalog = new InMemoryRagCatalogStore();
        var keyword = new ConcurrencyTrackingKeywordBackend();
        var service = CreateService(
            graph,
            vectors,
            entityExtractor: new ThrowingEntityExtractor(),
            chunks: [Chunk("Some content", null, ["paragraph"])],
            keywordBackend: keyword,
            catalog: catalog,
            ingestionOptions: new RagIngestionOptions { FailDocumentOnEntityExtractionError = true });

        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<EntityExtractionFailedException>(async () => await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "Some content"),
            cancellationToken: TestContext.Current.CancellationToken));

        var document = Assert.Single(await catalog.ListDocumentsAsync(
            collection.Id, "tenant-a", TestContext.Current.CancellationToken));
        Assert.Equal(RagDocumentStatus.Failed, document.Status);
        Assert.Equal(EntityExtractionFailedException.Reason, document.Error);
        Assert.Empty(graph.Indexed);
        var filter = Assert.Single(vectors.DeletedFilters);
        Assert.Equal(document.Id.ToString(), filter[RagMetadataKeys.DocumentId]);
        Assert.Equal(1, keyword.DeletedCount);
    }

    [Fact]
    public async Task AddDocument_ExtractorBudgetFailure_KeepsCategoryAndFailsDocument()
    {
        var catalog = new InMemoryRagCatalogStore();
        var service = CreateService(
            new FakeGraphDocumentStore(),
            entityExtractor: new ThrowingEntityExtractor(new LariException(LariErrorCategory.BudgetExceeded, "budget spent")),
            chunks: [Chunk("Some content", null, ["paragraph"])],
            catalog: catalog);
        var collection = await CreateGraphCollectionAsync(service);

        var thrown = await Assert.ThrowsAsync<LariException>(async () => await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "Some content"),
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.BudgetExceeded, thrown.Category);
        var document = Assert.Single(await catalog.ListDocumentsAsync(
            collection.Id, "tenant-a", TestContext.Current.CancellationToken));
        Assert.Equal(RagDocumentStatus.Failed, document.Status);
    }

    [Fact]
    public async Task AddDocument_WithoutGraphStore_SkipsExtraction()
    {
        var extractor = new StubEntityExtractor();
        var service = CreateService(
            new FakeGraphDocumentStore(),
            entityExtractor: extractor,
            chunks: [Chunk("Some content", null, ["paragraph"])],
            graphStore: new NullGraphDocumentStore());
        var collection = await CreateGraphCollectionAsync(service);

        var document = await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "Some content"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        Assert.Null(document.Warning);
        Assert.Equal(0, extractor.CallCount);
    }

    [Fact]
    public void IsRetryable_BudgetExceeded_IsFalse()
    {
        Assert.False(RagIngestionRunner.IsRetryable(new LariException(LariErrorCategory.BudgetExceeded, "budget")));
        Assert.False(RagIngestionRunner.IsRetryable(new EntityExtractionFailedException(
            new LariException(LariErrorCategory.BudgetExceeded, "budget"))));
        Assert.True(RagIngestionRunner.IsRetryable(new EntityExtractionFailedException(new TimeoutException())));
        Assert.True(RagIngestionRunner.IsRetryable(new LariException(LariErrorCategory.RateLimited, "slow down")));
    }

    [Fact]
    public async Task AddDocument_ExtractorFailure_IsCounted()
    {
        var measurements = new List<long>();
        var tagCounts = new List<int>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Name == "rag.ingest.entity_extraction.failed")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            lock (measurements) { measurements.Add(value); tagCounts.Add(tags.Length); }
        });
        listener.Start();
        var service = CreateService(
            new FakeGraphDocumentStore(),
            entityExtractor: new ThrowingEntityExtractor(),
            chunks: [Chunk("Some content", null, ["paragraph"])]);
        var collection = await CreateGraphCollectionAsync(service);

        await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "Some content"),
            cancellationToken: TestContext.Current.CancellationToken);

        lock (measurements)
        {
            Assert.Equal(1L, Assert.Single(measurements));
            // A tenant is never a metric label.
            Assert.Equal(0, Assert.Single(tagCounts));
        }
    }

    [Fact]
    public async Task AddDocument_WithoutExtractor_StillFinishesReady()
    {
        var service = CreateService(
            new FakeGraphDocumentStore(),
            chunks: [Chunk("Some content", null, ["paragraph"])]);
        var collection = await CreateGraphCollectionAsync(service);

        var document = await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "Some content"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
    }

    [Fact]
    public async Task AddDocument_ThreadsSectionMetadataIntoVectorRecords()
    {
        var vectors = new TestVectorStore();
        var service = CreateService(new FakeGraphDocumentStore(), vectors, chunks:
        [
            Chunk("Refund within thirty days", "Policies > Refunds", ["paragraph", "quote"])
        ]);

        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);
        await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand(
                "Refund policy",
                null,
                [],
                3,
                "refunds.md",
                "text/markdown",
                "Refund within thirty days"), cancellationToken: TestContext.Current.CancellationToken);

        var record = Assert.Single(vectors.Records);
        Assert.Equal("Policies > Refunds", record.Metadata![RagMetadataKeys.SectionPath]);
        Assert.Equal("paragraph, quote", record.Metadata[RagMetadataKeys.BlockTypes]);
    }

    [Fact]
    public async Task AddDocument_ThrowingGraphStore_DoesNotFailIngestion()
    {
        var vectors = new TestVectorStore();
        var graph = new FakeGraphDocumentStore { ThrowOnIndex = true };
        var service = CreateService(
            graph,
            vectors,
            chunks: [Chunk("Some content", null, ["paragraph"])]);

        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);
        var document = await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand(
                "Doc",
                null,
                [],
                3,
                "doc.txt",
                "text/plain",
                "Some content"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        Assert.Single(vectors.Records);
        Assert.Empty(graph.Indexed);
    }

    [Fact]
    public async Task DeleteDocument_RemovesGraphDocumentForTenant()
    {
        var graph = new FakeGraphDocumentStore();
        var service = CreateService(graph, chunks: [Chunk("Some content", null, ["paragraph"])]);

        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);
        var document = await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand(
                "Doc",
                null,
                [],
                3,
                "doc.txt",
                "text/plain",
                "Some content"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(await service.DeleteDocumentAsync(
            document.Id,
            "tenant-a", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains((document.TenantId, document.Id), graph.Deleted);
    }

    [Fact]
    public async Task AddDocument_IndexesTheCollectionIdOnTheGraphDocument()
    {
        var graph = new FakeGraphDocumentStore();
        var service = CreateService(graph, chunks: [Chunk("Some content", null, ["paragraph"])]);
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);

        await AddDocumentAsync(service, collection.Id, "First");

        Assert.Equal(collection.Id, Assert.Single(graph.Indexed).CollectionId);
    }

    [Fact]
    public async Task DeleteCollection_RemovesGraphDocumentsOfItsDocuments()
    {
        var graph = new FakeGraphDocumentStore();
        var service = CreateService(graph, chunks: [Chunk("Some content", null, ["paragraph"])]);
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);
        var first = await AddDocumentAsync(service, collection.Id, "First");
        var second = await AddDocumentAsync(service, collection.Id, "Second");

        Assert.True(await service.DeleteCollectionAsync(
            collection.Id,
            "tenant-a", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains(("tenant-a", first.Id), graph.Deleted);
        Assert.Contains(("tenant-a", second.Id), graph.Deleted);
    }

    [Fact]
    public async Task DeleteCollection_RemovesKeywordEntriesOfItsDocuments()
    {
        var keyword = new InMemoryKeywordRetrievalBackend();
        var service = CreateService(
            new FakeGraphDocumentStore(),
            chunks: [Chunk("refund policy paragraph", null, ["paragraph"])],
            keywordBackend: keyword);
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);
        await AddDocumentAsync(service, collection.Id, "First");
        Assert.NotEmpty(await keyword.SearchAsync(
            collection.VectorStoreName, "refund", 5, TestContext.Current.CancellationToken));

        await service.DeleteCollectionAsync(
            collection.Id,
            "tenant-a", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(await keyword.SearchAsync(
            collection.VectorStoreName, "refund", 5, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteCollection_WhenTheGraphDeleteFails_StillDeletesTheCollection()
    {
        var graph = new FakeGraphDocumentStore { ThrowOnDelete = true };
        var service = CreateService(graph, chunks: [Chunk("Some content", null, ["paragraph"])]);
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);
        await AddDocumentAsync(service, collection.Id, "First");

        Assert.True(await service.DeleteCollectionAsync(
            collection.Id,
            "tenant-a", cancellationToken: TestContext.Current.CancellationToken));
    }

    private static ValueTask<RagDocumentRecord> AddDocumentAsync(
        DefaultRagManagementService service,
        Guid collectionId,
        string title)
        => service.AddDocumentAsync(
            collectionId,
            "tenant-a",
            new SaveRagDocumentCommand(
                title,
                null,
                [],
                3,
                $"{title}.txt",
                "text/plain",
                $"Some content of {title}"), cancellationToken: TestContext.Current.CancellationToken);

    [Fact]
    public async Task UpdateDocument_DeletesThenReindexesGraphDocument()
    {
        var graph = new FakeGraphDocumentStore();
        var service = CreateService(graph, chunks: [Chunk("Some content", null, ["paragraph"])]);

        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);
        var document = await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand(
                "Doc",
                null,
                [],
                3,
                "doc.txt",
                "text/plain",
                "Some content"), cancellationToken: TestContext.Current.CancellationToken);

        var updated = await service.UpdateDocumentAsync(
            document.Id,
            "tenant-a",
            new SaveRagDocumentCommand(
                "Renamed doc",
                null,
                [],
                3,
                "doc.txt",
                "text/plain",
                "Some content"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(updated);
        Assert.Contains((document.TenantId, document.Id), graph.Deleted);
        Assert.Equal(2, graph.Indexed.Count);
    }

    [Fact]
    public async Task Search_WhenQueryEntityExtractionFails_ReturnsVectorResults()
    {
        var vectors = new TestVectorStore { SearchResults = [VectorHit("Refund policy text", 0.9)] };
        var service = CreateService(new FakeGraphDocumentStore(), vectors, entityExtractor: new ThrowingEntityExtractor());
        var collection = await CreateGraphCollectionAsync(service);

        var results = await service.SearchAsync(collection.Id, "tenant-a", "refund", 5, TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.Equal("Refund policy text", result.Content);
        Assert.DoesNotContain("graphScore", result.Metadata.Keys);
        Assert.Equal(await PlainVectorScoreAsync(service), result.Score, 6);
    }

    [Fact]
    public async Task Search_WhenGraphScoringExceedsTheBudget_ReturnsPlainVectorScores()
    {
        var vectors = new TestVectorStore { SearchResults = [VectorHit("Refund policy text", 0.9)] };
        var graph = new FakeGraphDocumentStore { ChunkEntitiesDelay = TimeSpan.FromSeconds(10) };
        var service = CreateService(graph, vectors, entityExtractor: new StubEntityExtractor());
        var collection = await CreateGraphCollectionAsync(service);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var results = await service.SearchAsync(collection.Id, "tenant-a", "refund", 5, TestContext.Current.CancellationToken);
        watch.Stop();

        var result = Assert.Single(results);
        Assert.DoesNotContain("graphScore", result.Metadata.Keys);
        Assert.Equal(await PlainVectorScoreAsync(service), result.Score, 6);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"The search took {watch.Elapsed}.");
    }

    /// <summary>The score the same search gets from a collection that has the graph turned off.</summary>
    private static async Task<double> PlainVectorScoreAsync(DefaultRagManagementService service)
    {
        var plain = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Plain", null, 2),
            TestContext.Current.CancellationToken);
        return Assert.Single(await service.SearchAsync(plain.Id, "tenant-a", "refund", 5, TestContext.Current.CancellationToken)).Score;
    }

    private static async Task<RagCollectionRecord> CreateGraphCollectionAsync(DefaultRagManagementService service)
        => await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand(
                "Docs",
                null,
                2,
                HybridSearch: new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, MaxResults = 10, GraphTimeoutMilliseconds = 100 }),
            TestContext.Current.CancellationToken);

    private static VectorSearchResult VectorHit(string content, double score)
        => new(
            Guid.CreateVersion7().ToString(),
            score,
            new Dictionary<string, object>
            {
                [RagMetadataKeys.Content] = content,
                [RagMetadataKeys.DocumentId] = "doc-1",
                [RagMetadataKeys.ChunkIndex] = 0
            });

    /// <summary>A recorder whose budget gate refuses the purposes it is given, as a used-up budget does.</summary>
    private sealed class BlockingRecorder(params EmbeddingUsagePurpose[] blocked) : IModelCallUsageRecorder
    {
        public ValueTask<IAsyncDisposable> BeginCallAsync(
            EmbeddingUsagePurpose purpose, long estimatedTokens, CancellationToken cancellationToken = default)
            => blocked.Contains(purpose)
                ? throw new SupportingCallBlockedException(purpose, "budget used up")
                : ValueTask.FromResult<IAsyncDisposable>(IModelCallUsageRecorder.NoHold.Instance);

        public ValueTask RecordAsync(
            EmbeddingUsagePurpose purpose, string? provider, string? model, Microsoft.Extensions.AI.UsageDetails? usage,
            CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task AddDocument_ExtractionBlockedByTheBudget_KeepsTheDocumentReadyAsGraphIncomplete()
    {
        var graph = new FakeGraphDocumentStore();
        var catalog = new InMemoryRagCatalogStore();
        // Strict mode too: a used-up budget is not an extraction failure, the document is searchable and carries the warning.
        var service = CreateService(
            graph,
            entityExtractor: new ThrowingEntityExtractor(new SupportingCallBlockedException(EmbeddingUsagePurpose.EntityExtraction, "budget used up")),
            chunks: [Chunk("Some content", null, ["paragraph"])],
            catalog: catalog,
            ingestionOptions: new RagIngestionOptions { FailDocumentOnEntityExtractionError = true });
        var collection = await CreateGraphCollectionAsync(service);

        var document = await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "Some content"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        Assert.Equal(RagIngestionRunner.GraphIncompleteWarning, document.Warning);
        Assert.Null(document.Error);
    }

    [Fact]
    public async Task AddDocument_EmbeddingBlockedByTheBudget_FailsWithTheBudgetAndWritesNothing()
    {
        var graph = new FakeGraphDocumentStore();
        var vectors = new TestVectorStore();
        var catalog = new InMemoryRagCatalogStore();
        var service = CreateService(
            graph,
            vectors,
            chunks: [Chunk("Some content", null, ["paragraph"])],
            catalog: catalog,
            usageRecorder: new BlockingRecorder(EmbeddingUsagePurpose.RagIngest));
        var collection = await CreateGraphCollectionAsync(service);

        var thrown = await Assert.ThrowsAsync<LariException>(async () => await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "Some content"),
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.BudgetExceeded, thrown.Category);
        var document = Assert.Single(await catalog.ListDocumentsAsync(
            collection.Id, "tenant-a", TestContext.Current.CancellationToken));
        Assert.Equal(RagDocumentStatus.Failed, document.Status);
        Assert.Empty(graph.Indexed);
    }

    [Fact]
    public void ABlockedSupportingCallAndABudgetStopAreNeverRetried()
    {
        Assert.False(RagIngestionRunner.IsRetryable(new SupportingCallBlockedException(EmbeddingUsagePurpose.EntityExtraction, "budget used up")));
        Assert.False(RagIngestionRunner.IsRetryable(new LariException(LariErrorCategory.BudgetExceeded, "budget used up")));
    }

    private static DefaultRagManagementService CreateService(
        FakeGraphDocumentStore graph,
        TestVectorStore? vectors = null,
        IReadOnlyList<TextChunk>? chunks = null,
        IEntityExtractor? entityExtractor = null,
        IKeywordRetrievalBackend? keywordBackend = null,
        InMemoryRagCatalogStore? catalog = null,
        RagIngestionOptions? ingestionOptions = null,
        IGraphDocumentStore? graphStore = null,
        IModelCallUsageRecorder? usageRecorder = null)
    {
        var store = vectors ?? new TestVectorStore();
        return new DefaultRagManagementService(
            catalog ?? new InMemoryRagCatalogStore(),
            store,
            new DefaultRagService(store, new CapturingEmbeddingGenerator()),
            new StubChunker(chunks ?? [Chunk("Default content", null, ["paragraph"])]),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 100,
            graphDocumentStore: graphStore ?? graph,
            entityExtractor: entityExtractor,
            keywordBackend: keywordBackend,
            ingestionOptions: ingestionOptions,
            usageRecorder: usageRecorder);
    }

    private static TextChunk Chunk(
        string content,
        string? sectionPath,
        IEnumerable<string> blockTypes)
    {
        var metadata = new Dictionary<string, object>
        {
            [RagMetadataKeys.BlockTypes] = blockTypes.ToList()
        };
        if (sectionPath is not null)
        {
            metadata[RagMetadataKeys.SectionPath] = sectionPath;
        }
        return new TextChunk(content, content.Length, metadata);
    }
}

internal sealed class StubChunker(IReadOnlyList<TextChunk> chunks) : ITextChunker
{
    public Task<IEnumerable<TextChunk>> ChunkAsync(
        string text,
        int maxTokensPerChunk,
        int overlapTokens = 0,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IEnumerable<TextChunk>>(chunks);
}

internal sealed class StubEntityExtractor : IEntityExtractor
{
    public string Name => "StubEntityExtractor";
    private int _callCount;

    public int CallCount => Volatile.Read(ref _callCount);

    public Task<IReadOnlyList<GraphEntity>> ExtractAsync(
        string content,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _callCount);
        return Task.FromResult<IReadOnlyList<GraphEntity>>(content.StartsWith("Microsoft", StringComparison.Ordinal)
            ?
            [
                Entity("Microsoft", "organization"),
                Entity("Seattle", "location")
            ]
            :
            [
                Entity("Apple", "organization"),
                Entity("iPhone", "product")
            ]);
    }

    private static GraphEntity Entity(string name, string type)
        => new($"entity-{name.ToLowerInvariant()}", name, type, name.ToLowerInvariant());
}

internal sealed class ConcurrencyTrackingEntityExtractor : IEntityExtractor
{
    private int _current;
    private int _max;
    private int _calls;

    public string Name => "ConcurrencyTrackingEntityExtractor";
    public int MaxConcurrency => Volatile.Read(ref _max);
    public int CallCount => Volatile.Read(ref _calls);
    public System.Collections.Concurrent.ConcurrentBag<ModelCallAttribution?> Attributions { get; } = [];

    public async Task<IReadOnlyList<GraphEntity>> ExtractAsync(
        string content,
        CancellationToken cancellationToken = default)
    {
        Attributions.Add(ModelCallUsageScope.Current);
        Interlocked.Increment(ref _calls);
        var running = Interlocked.Increment(ref _current);
        int seen;
        while (running > (seen = Volatile.Read(ref _max)))
        {
            Interlocked.CompareExchange(ref _max, running, seen);
        }

        await Task.Delay(20, cancellationToken);
        Interlocked.Decrement(ref _current);
        return [new GraphEntity($"entity-{content}", content, "topic", content.ToLowerInvariant())];
    }
}

internal sealed class ConcurrencyTrackingKeywordBackend : IKeywordRetrievalBackend
{
    private int _current;
    private int _max;
    private int _indexed;

    public int MaxConcurrency => Volatile.Read(ref _max);
    public int IndexedCount => Volatile.Read(ref _indexed);

    public async Task IndexAsync(
        string collectionName,
        string chunkId,
        string content,
        IDictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        var running = Interlocked.Increment(ref _current);
        int seen;
        while (running > (seen = Volatile.Read(ref _max)))
        {
            Interlocked.CompareExchange(ref _max, running, seen);
        }

        await Task.Delay(20, cancellationToken);
        Interlocked.Decrement(ref _current);
        Interlocked.Increment(ref _indexed);
    }

    private int _deleted;
    public int DeletedCount => Volatile.Read(ref _deleted);

    public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _deleted);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RankedResult>> SearchAsync(
        string collectionName,
        string query,
        int limit,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<RankedResult>>([]);
}

internal sealed class ThrowingEntityExtractor(Exception? failure = null) : IEntityExtractor
{
    public string Name => "ThrowingEntityExtractor";

    public Task<IReadOnlyList<GraphEntity>> ExtractAsync(
        string content,
        CancellationToken cancellationToken = default)
        => throw failure ?? new InvalidOperationException("extractor unavailable");
}

internal sealed class FakeGraphDocumentStore : IGraphDocumentStore
{
    public List<GraphDocument> Indexed { get; } = [];
    public List<(string TenantId, Guid DocumentId)> Deleted { get; } = [];
    public bool ThrowOnIndex { get; set; }
    public bool ThrowOnDelete { get; init; }
    public TimeSpan ChunkEntitiesDelay { get; init; }

    public ModuleCategory? RequiredCategory => ModuleCategory.GraphStorage;

    public Task IndexDocumentAsync(
        GraphDocument document,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnIndex)
        {
            throw new InvalidOperationException("graph store unavailable");
        }
        Indexed.Add(document);
        return Task.CompletedTask;
    }

    public Task DeleteDocumentAsync(
        string tenantId,
        Guid documentId,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnDelete)
        {
            throw new InvalidOperationException("graph store unavailable");
        }
        Deleted.Add((tenantId, documentId));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<GraphChunk>> SearchAsync(
        string tenantId,
        string query,
        int limit = 10,
        Guid? collectionId = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<GraphChunk>>([]);

    public async Task<IReadOnlyList<GraphEntity>> GetChunkEntitiesAsync(
        string tenantId,
        string chunkId,
        CancellationToken cancellationToken = default)
    {
        if (ChunkEntitiesDelay > TimeSpan.Zero)
        {
            await Task.Delay(ChunkEntitiesDelay, cancellationToken);
        }

        return [];
    }
}
