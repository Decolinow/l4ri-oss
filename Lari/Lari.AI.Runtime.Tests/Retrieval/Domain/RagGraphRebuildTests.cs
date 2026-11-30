using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// <c>IRagManagementService.RebuildGraphAsync</c>: re-extracts only the knowledge graph of a Ready document from the chunk texts the
/// vector store holds, with no embedding, replacing the document's graph and clearing (or setting again) the
/// <c>graph_incomplete</c> warning.
/// </summary>
public sealed class RagGraphRebuildTests
{
    private const string Tenant = "tenant-a";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Rebuild_AfterAFailedExtraction_ReplacesTheGraphFromTheStoredChunksWithoutEmbedding_AndClearsTheWarning()
    {
        var harness = new Harness();
        harness.Extractor.Fail = true;
        var (collection, document) = await harness.IngestAsync();
        Assert.Equal(RagIngestionRunner.GraphIncompleteWarning, document.Warning);
        var embeddedBefore = harness.Embeddings.InputBatches.Count;
        var vectorsBefore = harness.Vectors.Records.Count;
        harness.Extractor.Fail = false;
        harness.Extractor.Attributions.Clear();

        var accepted = await RebuildAsRequesterAsync(harness, document.Id, "user-7");

        Assert.NotNull(accepted);
        Assert.Equal(RagDocumentStatus.Ready, accepted!.Status);
        Assert.True(accepted.GraphRebuildUntil > DateTimeOffset.UtcNow);
        await harness.Service.WaitForGraphRebuildAsync(document.Id);

        var stored = (await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct))!;
        Assert.Null(stored.Warning);
        Assert.Null(stored.GraphRebuildUntil);
        Assert.Equal(RagDocumentStatus.Ready, stored.Status);
        Assert.Equal(document.ChunkIds, stored.ChunkIds);

        // Only the graph was touched: no embedding call, no vector write, and the old graph document was replaced.
        Assert.Equal(embeddedBefore, harness.Embeddings.InputBatches.Count);
        Assert.Equal(vectorsBefore, harness.Vectors.Records.Count);
        Assert.Contains((Tenant, document.Id), harness.Graph.Deleted);
        var rebuilt = harness.Graph.Indexed.Last();
        Assert.Equal(document.Id, rebuilt.Id);
        Assert.Equal(["First paragraph", "Second paragraph"], rebuilt.Chunks.Select(chunk => chunk.Content));
        Assert.Equal([$"{document.Id}-0", $"{document.Id}-1"], rebuilt.Chunks.Select(chunk => chunk.Id));
        Assert.Equal("Policies > Refunds", rebuilt.Chunks[0].SectionPath);
        Assert.Equal("paragraph", rebuilt.Chunks[0].BlockType);
        Assert.All(rebuilt.Chunks, chunk => Assert.NotEmpty(chunk.Entities!));

        // The extraction ran once per chunk, attributed to the requesting user and the collection.
        Assert.Equal(2, harness.Extractor.Attributions.Count);
        Assert.All(harness.Extractor.Attributions, attribution =>
        {
            Assert.Equal("user-7", attribution!.UserId);
            Assert.Equal("rag", attribution.ModuleName);
            Assert.Equal(collection.Name, attribution.Collection);
            Assert.Equal(Tenant, attribution.TenantId);
        });
    }

    [Fact]
    public async Task Rebuild_WhenExtractionFailsAgain_KeepsTheExistingGraphAndTheWarning()
    {
        var harness = new Harness();
        var (_, document) = await harness.IngestAsync();
        var graphDocumentsBefore = harness.Graph.Indexed.Count;
        harness.Extractor.Fail = true;

        await harness.Service.RebuildGraphAsync(document.Id, Tenant, Ct);
        await harness.Service.WaitForGraphRebuildAsync(document.Id);

        var stored = (await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct))!;
        Assert.Equal(RagIngestionRunner.GraphIncompleteWarning, stored.Warning);
        Assert.Null(stored.GraphRebuildUntil);
        Assert.Equal(RagDocumentStatus.Ready, stored.Status);
        // The graph the document already had was not erased by the failed attempt.
        Assert.Empty(harness.Graph.Deleted);
        Assert.Equal(graphDocumentsBefore, harness.Graph.Indexed.Count);
    }

    [Fact]
    public async Task Rebuild_WhenTheBudgetIsSpent_EndsReadyWithTheWarningAndDoesNotThrow()
    {
        var harness = new Harness();
        var (_, document) = await harness.IngestAsync();
        harness.Extractor.Failure = new LariException(LariErrorCategory.BudgetExceeded, "budget spent");
        harness.Extractor.Fail = true;

        await harness.Service.RebuildGraphAsync(document.Id, Tenant, Ct);
        await harness.Service.WaitForGraphRebuildAsync(document.Id);

        var stored = (await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct))!;
        Assert.Equal(RagDocumentStatus.Ready, stored.Status);
        Assert.Equal(RagIngestionRunner.GraphIncompleteWarning, stored.Warning);
        Assert.Null(stored.GraphRebuildUntil);
    }

    [Fact]
    public async Task Rebuild_WhenAGraphWriteFails_SetsTheWarningAgain()
    {
        var harness = new Harness();
        var (_, document) = await harness.IngestAsync();
        harness.Graph.ThrowOnIndex = true;

        await harness.Service.RebuildGraphAsync(document.Id, Tenant, Ct);
        await harness.Service.WaitForGraphRebuildAsync(document.Id);

        var stored = (await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct))!;
        Assert.Equal(RagIngestionRunner.GraphIncompleteWarning, stored.Warning);
        Assert.Null(stored.GraphRebuildUntil);
    }

    [Fact]
    public async Task Rebuild_WhenTheStoredChunkTextIsMissing_FailsWithoutTouchingTheGraph()
    {
        var harness = new Harness();
        var (_, document) = await harness.IngestAsync();
        await harness.Vectors.DeleteAsync("docs", document.ChunkIds[1], Ct);

        await harness.Service.RebuildGraphAsync(document.Id, Tenant, Ct);
        await harness.Service.WaitForGraphRebuildAsync(document.Id);

        var stored = (await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct))!;
        Assert.Equal(RagIngestionRunner.GraphIncompleteWarning, stored.Warning);
        Assert.Empty(harness.Graph.Deleted);
    }

    [Fact]
    public async Task Rebuild_OfAnUnknownDocumentOrAnotherTenantsDocument_ReturnsNull()
    {
        var harness = new Harness();
        var (_, document) = await harness.IngestAsync();

        Assert.Null(await harness.Service.RebuildGraphAsync(Guid.NewGuid(), Tenant, Ct));
        Assert.Null(await harness.Service.RebuildGraphAsync(document.Id, "tenant-b", Ct));
    }

    [Theory]
    [InlineData(RagDocumentStatus.Processing)]
    [InlineData(RagDocumentStatus.Failed)]
    public async Task Rebuild_OfADocumentThatIsNotReady_IsRefused(RagDocumentStatus status)
    {
        var harness = new Harness();
        var (_, document) = await harness.IngestAsync();
        await harness.Catalog.UpsertDocumentAsync(document with { Status = status }, Ct);

        var refusal = await Assert.ThrowsAsync<RagGraphRebuildNotPossibleException>(
            () => harness.Service.RebuildGraphAsync(document.Id, Tenant, Ct).AsTask());

        Assert.Equal(RagGraphRebuildNotPossibleException.NotReady, refusal.Code);
        Assert.Empty(harness.Graph.Deleted);
    }

    [Fact]
    public async Task Rebuild_WithoutAGraphStore_IsRefusedAndCostsNothing()
    {
        var harness = new Harness(withGraphStore: false);
        var (_, document) = await harness.IngestAsync();

        var refusal = await Assert.ThrowsAsync<RagGraphRebuildNotPossibleException>(
            () => harness.Service.RebuildGraphAsync(document.Id, Tenant, Ct).AsTask());

        Assert.Equal(RagGraphRebuildNotPossibleException.NoGraphStore, refusal.Code);
        Assert.Equal(0, harness.Extractor.CallCount);
        Assert.Null((await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct))!.GraphRebuildUntil);
    }

    [Fact]
    public async Task Rebuild_WithoutAnEntityExtractor_IsRefused()
    {
        var harness = new Harness(withExtractor: false);
        var (_, document) = await harness.IngestAsync();

        var refusal = await Assert.ThrowsAsync<RagGraphRebuildNotPossibleException>(
            () => harness.Service.RebuildGraphAsync(document.Id, Tenant, Ct).AsTask());

        Assert.Equal(RagGraphRebuildNotPossibleException.NoGraphStore, refusal.Code);
    }

    [Fact]
    public async Task Rebuild_WhileOneIsRunning_IsRefusedByThisInstanceAndByAnotherOverTheSameCatalog_ThenWorksAgain()
    {
        var harness = new Harness();
        var (_, document) = await harness.IngestAsync();
        var gate = harness.Extractor.BlockNextCalls();

        await harness.Service.RebuildGraphAsync(document.Id, Tenant, Ct);

        var sameInstance = await Assert.ThrowsAsync<RagGraphRebuildNotPossibleException>(
            () => harness.Service.RebuildGraphAsync(document.Id, Tenant, Ct).AsTask());
        Assert.Equal(RagGraphRebuildNotPossibleException.AlreadyRunning, sameInstance.Code);
        // Another replica sees the marker in the catalog.
        using var otherReplica = harness.CreateAnotherService();
        var otherInstance = await Assert.ThrowsAsync<RagGraphRebuildNotPossibleException>(
            () => otherReplica.RebuildGraphAsync(document.Id, Tenant, Ct).AsTask());
        Assert.Equal(RagGraphRebuildNotPossibleException.AlreadyRunning, otherInstance.Code);

        gate.SetResult();
        await harness.Service.WaitForGraphRebuildAsync(document.Id);
        Assert.Null((await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct))!.Warning);

        // Idempotent: a second rebuild replaces the graph again, one graph document at a time.
        await harness.Service.RebuildGraphAsync(document.Id, Tenant, Ct);
        await harness.Service.WaitForGraphRebuildAsync(document.Id);
        Assert.Equal(2, harness.Graph.Deleted.Count(entry => entry.DocumentId == document.Id));
        Assert.Equal(document.Id, harness.Graph.Indexed.Last().Id);
    }

    [Fact]
    public async Task Rebuild_AMarkerWhoseLeaseExpired_DoesNotBlockANewRebuild()
    {
        var harness = new Harness();
        var (_, document) = await harness.IngestAsync();
        await harness.Catalog.UpsertDocumentAsync(document with { GraphRebuildUntil = DateTimeOffset.UtcNow.AddMinutes(-1) }, Ct);

        var accepted = await harness.Service.RebuildGraphAsync(document.Id, Tenant, Ct);
        await harness.Service.WaitForGraphRebuildAsync(document.Id);

        Assert.NotNull(accepted);
        Assert.Null((await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct))!.GraphRebuildUntil);
    }

    [Fact]
    public async Task Rebuild_WhileTheMarkerIsRenewed_AndTheDocumentIsDeleted_StopsAndLeavesNoGraphBehind()
    {
        var harness = new Harness(lease: TimeSpan.FromMilliseconds(300));
        var (_, document) = await harness.IngestAsync();
        var graphDocumentsBefore = harness.Graph.Indexed.Count;
        harness.Extractor.BlockNextCalls();
        var callsBeforeRebuild = harness.Extractor.CallCount;
        var firstMarker = (await harness.Service.RebuildGraphAsync(document.Id, Tenant, Ct))!.GraphRebuildUntil!.Value;
        await WaitUntilAsync(() => Task.FromResult(harness.Extractor.CallCount > callsBeforeRebuild));

        // The marker is renewed while the rebuild waits.
        await WaitUntilAsync(async () => (await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct))!.GraphRebuildUntil > firstMarker);

        // Deleting the document stops the rebuild at the next renewal; nothing is written for it.
        await harness.Service.DeleteDocumentAsync(document.Id, Tenant, Ct);
        await harness.Service.WaitForGraphRebuildAsync(document.Id).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Null(await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct));
        Assert.Equal(graphDocumentsBefore, harness.Graph.Indexed.Count);
    }

    [Fact]
    public async Task Rebuild_OfADocumentThatWasDeletedWhileItRan_RemovesTheGraphItWrote()
    {
        var harness = new Harness();
        var (_, document) = await harness.IngestAsync();
        var gate = harness.Extractor.BlockNextCalls();
        var callsBeforeRebuild = harness.Extractor.CallCount;
        await harness.Service.RebuildGraphAsync(document.Id, Tenant, Ct);
        // The rebuild has read the stored chunks and waits inside the extraction.
        await WaitUntilAsync(() => Task.FromResult(harness.Extractor.CallCount > callsBeforeRebuild));

        await harness.Service.DeleteDocumentAsync(document.Id, Tenant, Ct);
        var deletedBeforeRelease = harness.Graph.Deleted.Count;
        gate.SetResult();
        await harness.Service.WaitForGraphRebuildAsync(document.Id);

        Assert.Null(await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct));
        // The rebuild's own replace, then the cleanup of what it wrote for a document that no longer exists.
        Assert.True(harness.Graph.Deleted.Count > deletedBeforeRelease, $"before={deletedBeforeRelease} after={harness.Graph.Deleted.Count} indexed={harness.Graph.Indexed.Count} calls={harness.Extractor.CallCount}");
    }

    private static async Task<RagDocumentRecord?> RebuildAsRequesterAsync(Harness harness, Guid documentId, string userId)
    {
        using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, userId));
        return await harness.Service.RebuildGraphAsync(documentId, Tenant, Ct);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "The condition did not become true in time.");
            await Task.Delay(25, Ct);
        }
    }

    private sealed class Harness
    {
        private readonly bool _withGraphStore;
        private readonly bool _withExtractor;
        private readonly TimeSpan? _lease;

        public Harness(bool withGraphStore = true, bool withExtractor = true, TimeSpan? lease = null)
        {
            _withGraphStore = withGraphStore;
            _withExtractor = withExtractor;
            _lease = lease;
            Service = CreateAnotherService();
        }

        public InMemoryRagCatalogStore Catalog { get; } = new();
        public PayloadVectorStore Vectors { get; } = new();
        public CapturingEmbeddingGenerator Embeddings { get; } = new();
        public FakeGraphDocumentStore Graph { get; } = new();
        public SwitchableExtractor Extractor { get; } = new();
        public DefaultRagManagementService Service { get; }

        public DefaultRagManagementService CreateAnotherService()
            => new(
                Catalog,
                Vectors,
                new DefaultRagService(Vectors, Embeddings),
                new StubChunker(
                [
                    new TextChunk("First paragraph", 2, new Dictionary<string, object>
                    {
                        [RagMetadataKeys.SectionPath] = "Policies > Refunds",
                        [RagMetadataKeys.BlockTypes] = new List<string> { "paragraph" }
                    }),
                    new TextChunk("Second paragraph", 2, new Dictionary<string, object>
                    {
                        [RagMetadataKeys.BlockTypes] = new List<string> { "paragraph" }
                    })
                ]),
                defaultEmbeddingDimensions: 2,
                maxTokensPerChunk: 100,
                graphDocumentStore: _withGraphStore ? Graph : null,
                entityExtractor: _withExtractor ? Extractor : null,
                ingestionOptions: _lease is { } lease ? new RagIngestionOptions { Lease = lease } : null);

        public async Task<(RagCollectionRecord Collection, RagDocumentRecord Document)> IngestAsync()
        {
            var collection = await Service.CreateCollectionAsync(Tenant, new SaveRagCollectionCommand("Docs", null, 2), Ct);
            var document = await Service.AddDocumentAsync(
                collection.Id,
                Tenant,
                new SaveRagDocumentCommand("Handbook", "Policies", [], 3, "handbook.md", "text/markdown", "content"),
                Ct);
            return (collection, document);
        }
    }

    /// <summary>An entity extractor that can be switched to fail and made to wait, and that records the usage attribution it runs under.</summary>
    private sealed class SwitchableExtractor : IEntityExtractor
    {
        private TaskCompletionSource? _gate;
        private int _calls;

        public string Name => "SwitchableExtractor";
        public bool Fail { get; set; }
        public Exception? Failure { get; set; }
        public int CallCount => Volatile.Read(ref _calls);
        public System.Collections.Concurrent.ConcurrentBag<ModelCallAttribution?> Attributions { get; } = [];

        /// <summary>Makes the following calls wait until the returned source is completed or the call is cancelled.</summary>
        public TaskCompletionSource BlockNextCalls()
            => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<GraphEntity>> ExtractAsync(string content, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            Attributions.Add(ModelCallUsageScope.Current);
            if (_gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            if (Fail)
            {
                throw Failure ?? new InvalidOperationException("extractor unavailable");
            }

            return [new GraphEntity($"entity-{content}", content, "topic", content.ToLowerInvariant())];
        }
    }

    /// <summary>A vector store that keeps what is written to it, payload included, and answers point reads.</summary>
    private sealed class PayloadVectorStore : IVectorStore
    {
        private readonly Dictionary<string, VectorRecord> _points = [];

        public List<VectorRecord> Records => _points.Values.ToList();

        public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
        {
            foreach (var record in records)
            {
                _points[record.Id] = record;
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(
            string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VectorPoint>>(ids
                .Where(_points.ContainsKey)
                .Select(id => new VectorPoint(id, new Dictionary<string, object>(_points[id].Metadata ?? new Dictionary<string, object>())))
                .ToList());

        public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
        {
            _points.Remove(id);
            return Task.CompletedTask;
        }

        public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
        {
            foreach (var key in _points
                         .Where(point => filter.All(condition => point.Value.Metadata?.TryGetValue(condition.Key, out var value) == true
                                                                  && Equals(value?.ToString(), condition.Value?.ToString())))
                         .Select(point => point.Key)
                         .ToList())
            {
                _points.Remove(key);
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VectorSearchResult>>([]);

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => Task.FromResult<VectorCollectionInfo?>(null);

        public Task CreateCollectionAsync(string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
