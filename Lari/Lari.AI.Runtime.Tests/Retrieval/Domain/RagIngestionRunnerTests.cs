using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// The extracted ingestion runner and the recoverable document update: crash windows, retries, persisted
/// indexing options, progress and claim renewal. The existing ingestion suites pin the unchanged synchronous behavior.
/// </summary>
public sealed class RagIngestionRunnerTests
{
    private const string Tenant = "tenant-a";

    [Fact]
    public async Task AddDocument_StoresTheChunkingOptionsItWasGivenAndNullOtherwise()
    {
        var harness = new Harness(chunkCount: 2);
        var collection = await harness.CreateCollectionAsync();
        var options = new ChunkingOptions { MaxTokensPerChunk = 128, OverlapTokens = 8 };

        var withOptions = await harness.Service.AddDocumentAsync(
            collection.Id, Tenant, Command("one"), options, Ct);
        var withoutOptions = await harness.Service.AddDocumentAsync(
            collection.Id, Tenant, Command("two"), Ct);

        Assert.Equal(options, (await harness.Catalog.GetDocumentAsync(withOptions.Id, Tenant, Ct))!.IndexingOptions);
        Assert.Null((await harness.Catalog.GetDocumentAsync(withoutOptions.Id, Tenant, Ct))!.IndexingOptions);
    }

    [Fact]
    public async Task UpdateDocument_KeepsTheIndexingOptionsOfTheAdd()
    {
        var harness = new Harness(chunkCount: 2);
        var collection = await harness.CreateCollectionAsync();
        var options = new ChunkingOptions { MaxTokensPerChunk = 128, OverlapTokens = 8 };
        var added = await harness.Service.AddDocumentAsync(collection.Id, Tenant, Command("one"), options, Ct);

        var updated = await harness.Service.UpdateDocumentAsync(added.Id, Tenant, Command("new content"), Ct);

        Assert.Equal(options, updated!.IndexingOptions);
        Assert.Equal(options, (await harness.Catalog.GetDocumentAsync(added.Id, Tenant, Ct))!.IndexingOptions);
        Assert.Equal(RagDocumentStatus.Ready, updated.Status);
    }

    [Fact]
    public async Task UpdateDocument_WhenTheProcessStopsRightAfterTheFirstUpsert_LeavesProcessingWithTheNewContentAndNoChunkIds()
    {
        var harness = new Harness(chunkCount: 2);
        var collection = await harness.CreateCollectionAsync();
        var added = await harness.Service.AddDocumentAsync(collection.Id, Tenant, Command("old content"), Ct);
        Assert.Equal(RagDocumentStatus.Ready, added.Status);
        harness.Catalog.StopAfterNextDocumentUpsert = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.UpdateDocumentAsync(
            added.Id, Tenant, Command("new content"), Ct).AsTask());

        var stored = (await harness.Catalog.GetDocumentAsync(added.Id, Tenant, Ct))!;
        Assert.Equal(RagDocumentStatus.Processing, stored.Status);
        Assert.Empty(stored.ChunkIds);
        Assert.Equal("new content", stored.Content);
        Assert.Equal(0, stored.Attempt);
        // The synchronous update wrote the record already claimed: a worker takes the document over once that lease
        // has expired, never while the request could still be indexing it.
        Assert.NotNull(stored.ClaimedBy);
        Assert.True(stored.ClaimExpiresAt > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task UpdateDocument_WhenTheOldChunkDeleteFails_LeavesProcessingAndARetryRecoversIt()
    {
        var harness = new Harness(chunkCount: 3);
        var collection = await harness.CreateCollectionAsync();
        var added = await harness.Service.AddDocumentAsync(collection.Id, Tenant, Command("old content"), Ct);
        harness.Vectors.FailDeleteByFilterCalls = 1;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.UpdateDocumentAsync(
            added.Id, Tenant, Command("new content"), Ct).AsTask());

        var stuck = (await harness.Catalog.GetDocumentAsync(added.Id, Tenant, Ct))!;
        Assert.Equal(RagDocumentStatus.Processing, stuck.Status);

        var recovered = await harness.Service.Runner.RunAsync(collection, stuck, progress: null, Ct);

        Assert.Equal(RagDocumentStatus.Ready, recovered.Status);
        Assert.Equal(3, harness.Vectors.ChunkIdsOf(added.Id).Count);
        Assert.Equal(recovered.ChunkIds.Order(), harness.Vectors.ChunkIdsOf(added.Id).Order());
    }

    [Fact]
    public async Task Runner_RunTwiceOnTheSameDocument_LeavesExactlyOneSetOfChunks()
    {
        var harness = new Harness(chunkCount: 5);
        var collection = await harness.CreateCollectionAsync();
        var first = await harness.Service.AddDocumentAsync(collection.Id, Tenant, Command("content"), Ct);
        Assert.Equal(5, harness.Vectors.ChunkIdsOf(first.Id).Count);

        // A retry: the persisted record goes back to Processing and the runner runs it again.
        var retry = first with { Status = RagDocumentStatus.Processing };
        var second = await harness.Service.Runner.RunAsync(collection, retry, progress: null, Ct);

        Assert.Equal(RagDocumentStatus.Ready, second.Status);
        Assert.Equal(5, harness.Vectors.ChunkIdsOf(first.Id).Count);
        Assert.Equal(second.ChunkIds.Order(), harness.Vectors.ChunkIdsOf(first.Id).Order());
        Assert.Equal(second.ChunkIds.Order(), harness.Keyword.Ids.Order());
        Assert.Empty(second.ChunkIds.Intersect(first.ChunkIds));
    }

    [Fact]
    public async Task Runner_AfterAFailedAttemptThatWasCompensated_RetryLeavesOneSetOfChunks()
    {
        var harness = new Harness(chunkCount: 4);
        var collection = await harness.CreateCollectionAsync();
        harness.Keyword.FailIndexCalls = 1;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.AddDocumentAsync(
            collection.Id, Tenant, Command("content"), Ct).AsTask());

        var failed = Assert.Single(await harness.Catalog.ListDocumentsAsync(collection.Id, Tenant, Ct));
        Assert.Equal(RagDocumentStatus.Failed, failed.Status);
        Assert.Empty(harness.Vectors.ChunkIdsOf(failed.Id));
        Assert.Empty(harness.Keyword.Ids);

        var retried = await harness.Service.Runner.RunAsync(
            collection, failed with { Status = RagDocumentStatus.Processing, Error = null }, progress: null, Ct);

        Assert.Equal(RagDocumentStatus.Ready, retried.Status);
        Assert.Equal(4, harness.Vectors.ChunkIdsOf(failed.Id).Count);
        Assert.Equal(4, harness.Keyword.Ids.Count);
    }

    [Fact]
    public async Task Runner_WhenTheFailedStateCannotBeWritten_RethrowsTheOriginalErrorAndLeavesProcessing()
    {
        var harness = new Harness(chunkCount: 2);
        var collection = await harness.CreateCollectionAsync();
        harness.Keyword.FailIndexCalls = 1;
        harness.Catalog.FailUpsertOfStatus = RagDocumentStatus.Failed;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.AddDocumentAsync(
            collection.Id, Tenant, Command("content"), Ct).AsTask());

        Assert.Contains("keyword backend", exception.Message);
        var stored = Assert.Single(await harness.Catalog.ListDocumentsAsync(collection.Id, Tenant, Ct));
        Assert.Equal(RagDocumentStatus.Processing, stored.Status);
    }

    [Fact]
    public async Task Runner_ReportsProgressPerBatchOfSixtyFourAndRenewsAHeldClaimWithTheProgress()
    {
        var harness = new Harness(chunkCount: 130);
        var collection = await harness.CreateCollectionAsync();
        var document = await harness.SeedProcessingAsync(collection);
        var claimed = (await harness.Catalog.TryClaimDocumentAsync(
            document.Id, Tenant, "worker-1", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), Ct))!;
        var reports = new List<IngestionProgress>();

        var ready = await harness.Service.Runner.RunAsync(
            collection, claimed, new ListProgress(reports), Ct, cleanBeforeAttempt: false);

        Assert.Equal(
            [(130, 0), (130, 64), (130, 128), (130, 130)],
            reports.Select(report => (report.ChunksTotal, report.ChunksDone)));
        // 0: the guard before the total is recorded; 64, 128, 130: after each batch; 130: the guard before Ready.
        Assert.Equal([0, 64, 128, 130, 130], harness.Catalog.RenewedChunksDone);
        Assert.Equal(RagDocumentStatus.Ready, ready.Status);
        Assert.Null(ready.ClaimedBy);
        Assert.Null(ready.ClaimExpiresAt);
        Assert.Equal(130, ready.ChunksDone);
        Assert.Equal([64, 64, 2], harness.Vectors.UpsertBatchSizes);
    }

    [Fact]
    public async Task Runner_WhenTheClaimIsLost_StopsCompensatesAndDoesNotWriteFailed()
    {
        var harness = new Harness(chunkCount: 130);
        var collection = await harness.CreateCollectionAsync();
        var document = await harness.SeedProcessingAsync(collection);
        var claimed = (await harness.Catalog.TryClaimDocumentAsync(
            document.Id, Tenant, "worker-1", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), Ct))!;
        // The document is deleted while the worker runs: the renewal after the first batch refuses.
        harness.Catalog.RefuseRenewalFromChunksDone = 64;

        await Assert.ThrowsAsync<IngestionClaimLostException>(() => harness.Service.Runner.RunAsync(
            collection, claimed, progress: null, Ct, cleanBeforeAttempt: false).AsTask());

        Assert.Empty(harness.Vectors.ChunkIdsOf(document.Id));
        var stored = (await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct))!;
        Assert.Equal(RagDocumentStatus.Processing, stored.Status);
        Assert.Single(harness.Vectors.UpsertBatchSizes);
    }

    [Fact]
    public async Task SynchronousAddAndUpdate_HoldAndRenewTheirOwnClaimAndReleaseItWhenReady()
    {
        var harness = new Harness(chunkCount: 130);
        var collection = await harness.CreateCollectionAsync();
        var added = await harness.Service.AddDocumentAsync(collection.Id, Tenant, Command("content"), Ct);
        Assert.Equal([0, 64, 128, 130, 130], harness.Catalog.RenewedChunksDone);
        var updated = await harness.Service.UpdateDocumentAsync(added.Id, Tenant, Command("other"), Ct);

        Assert.Equal(10, harness.Catalog.RenewedChunksDone.Count);
        Assert.Equal(130, harness.Vectors.ChunkIdsOf(added.Id).Count);
        Assert.Equal(RagDocumentStatus.Ready, updated!.Status);
        var stored = (await harness.Catalog.GetDocumentAsync(added.Id, Tenant, Ct))!;
        Assert.Null(stored.ClaimedBy);
        Assert.Null(stored.ClaimExpiresAt);
        Assert.Equal(130, stored.ChunksTotal);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task GraphAndVectorChunkIndicesAgree()
    {
        // The chunker returns an empty chunk in the middle; the runner drops it, and the vector point, the catalog chunk id and the
        // graph chunk must still describe the same text at the same index.
        var harness = new Harness(0, new ListChunker("alpha", "   ", "gamma", "delta"));
        var collection = await harness.CreateCollectionAsync();

        var document = await harness.Service.AddDocumentAsync(collection.Id, Tenant, Command("content"), Ct);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        Assert.Equal(3, document.ChunkIds.Count);
        var graph = Assert.Single(harness.Graph.Indexed);
        Assert.Equal(3, graph.Chunks.Count);
        for (var index = 0; index < document.ChunkIds.Count; index++)
        {
            var point = harness.Vectors.Written.Single(record => record.Id == document.ChunkIds[index]);
            Assert.Equal(index, Convert.ToInt32(point.Metadata![RagMetadataKeys.ChunkIndex]));
            var graphChunk = graph.Chunks[index];
            Assert.Equal($"{document.Id}-{index}", graphChunk.Id);
            Assert.Equal(index, graphChunk.ChunkIndex);
            Assert.Equal(new[] { "alpha", "gamma", "delta" }[index], graphChunk.Content);
        }
    }

    private static SaveRagDocumentCommand Command(string content)
        => new("Doc", null, [], 3, "doc.txt", "text/plain", content);

    private sealed class Harness
    {
        public Harness(int chunkCount, ITextChunker? chunker = null)
        {
            Graph = new FakeGraphDocumentStore();
            var textChunker = chunker ?? new FixedChunker(chunkCount);
            Catalog = new ProbeCatalog(new InMemoryRagCatalogStore());
            Vectors = new StatefulVectorStore();
            Keyword = new StatefulKeywordBackend();
            Service = new DefaultRagManagementService(
                Catalog,
                Vectors,
                new DefaultRagService(Vectors, new CapturingEmbeddingGenerator()),
                textChunker,
                defaultEmbeddingDimensions: 2,
                graphDocumentStore: Graph,
                keywordBackend: Keyword,
                chunkerFactory: new FixedChunkerFactory(textChunker));
        }

        public ProbeCatalog Catalog { get; }
        public StatefulVectorStore Vectors { get; }
        public FakeGraphDocumentStore Graph { get; }
        public StatefulKeywordBackend Keyword { get; }
        public DefaultRagManagementService Service { get; }

        public async Task<RagCollectionRecord> CreateCollectionAsync()
            => await Service.CreateCollectionAsync(Tenant, new SaveRagCollectionCommand("Docs", null, 2), Ct);

        public async Task<RagDocumentRecord> SeedProcessingAsync(RagCollectionRecord collection)
        {
            var now = DateTimeOffset.UtcNow;
            var document = new RagDocumentRecord(
                Guid.CreateVersion7(), Tenant, collection.Id, "Doc", string.Empty, [], 3, "doc.txt", "text/plain",
                "content", RagDocumentStatus.Processing, [], null, now, now);
            await Catalog.UpsertDocumentAsync(document, Ct);
            return document;
        }
    }

    private sealed class ListProgress(List<IngestionProgress> reports) : IProgress<IngestionProgress>
    {
        public void Report(IngestionProgress value) => reports.Add(value);
    }

    private sealed class FixedChunker(int count) : ITextChunker
    {
        public Task<IEnumerable<TextChunk>> ChunkAsync(
            string text,
            int maxTokensPerChunk,
            int overlapTokens = 0,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<TextChunk>>(
                Enumerable.Range(0, count).Select(index => new TextChunk($"chunk {index} of {text}", 4)).ToList());
    }

    private sealed class ListChunker(params string[] texts) : ITextChunker
    {
        public Task<IEnumerable<TextChunk>> ChunkAsync(
            string text,
            int maxTokensPerChunk,
            int overlapTokens = 0,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<TextChunk>>(texts.Select(value => new TextChunk(value, 4)).ToList());
    }

    private sealed class FixedChunkerFactory(ITextChunker chunker) : IChunkerFactory
    {
        public ITextChunker Create(ChunkingOptions options, string? tenantId = null) => chunker;
    }

    private sealed class StatefulVectorStore : IVectorStore
    {
        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        private readonly Dictionary<string, string> _documentOfChunk = [];

        public int FailDeleteByFilterCalls { get; set; }
        public List<int> UpsertBatchSizes { get; } = [];
        public List<VectorRecord> Written { get; } = [];

        public IReadOnlyList<string> ChunkIdsOf(Guid documentId)
            => _documentOfChunk.Where(entry => entry.Value == documentId.ToString()).Select(entry => entry.Key).ToList();

        public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
        {
            var batch = records.ToList();
            UpsertBatchSizes.Add(batch.Count);
            Written.AddRange(batch);
            foreach (var record in batch)
            {
                _documentOfChunk[record.Id] = record.Metadata![RagMetadataKeys.DocumentId].ToString()!;
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VectorSearchResult>>([]);

        public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
        {
            _documentOfChunk.Remove(id);
            return Task.CompletedTask;
        }

        public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
        {
            if (FailDeleteByFilterCalls > 0)
            {
                FailDeleteByFilterCalls--;
                throw new InvalidOperationException("Simulated vector store failure.");
            }

            var documentId = filter[RagMetadataKeys.DocumentId].ToString();
            foreach (var key in _documentOfChunk.Where(entry => entry.Value == documentId).Select(entry => entry.Key).ToList())
            {
                _documentOfChunk.Remove(key);
            }

            return Task.CompletedTask;
        }

        public Task CreateCollectionAsync(string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class StatefulKeywordBackend : IKeywordRetrievalBackend
    {
        private readonly HashSet<string> _ids = [];

        public int FailIndexCalls { get; set; }
        public IReadOnlyCollection<string> Ids => _ids.ToList();

        public Task IndexAsync(string collectionName, string chunkId, string content, IDictionary<string, object>? metadata = null, CancellationToken cancellationToken = default)
        {
            lock (_ids)
            {
                if (FailIndexCalls > 0)
                {
                    FailIndexCalls--;
                    throw new InvalidOperationException("Simulated keyword backend failure.");
                }

                _ids.Add(chunkId);
            }

            return Task.CompletedTask;
        }

        public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default)
        {
            lock (_ids)
            {
                _ids.Remove(chunkId);
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RankedResult>> SearchAsync(string collectionName, string query, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RankedResult>>([]);
    }

    /// <summary>An in-memory catalog with the knobs the crash and failure windows need.</summary>
    private sealed class ProbeCatalog(InMemoryRagCatalogStore inner) : IRagCatalogStore
    {
        public bool StopAfterNextDocumentUpsert { get; set; }
        public RagDocumentStatus? FailUpsertOfStatus { get; set; }
        public int RenewalsToRefuse { get; set; }
        public int? RefuseRenewalFromChunksDone { get; set; }
        public List<int> RenewedChunksDone { get; } = [];

        public ValueTask<RagCollectionRecord?> GetCollectionAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => inner.GetCollectionAsync(id, tenantId, cancellationToken);

        public ValueTask<IReadOnlyList<RagCollectionRecord>> ListCollectionsAsync(string tenantId, CancellationToken cancellationToken = default)
            => inner.ListCollectionsAsync(tenantId, cancellationToken);

        public ValueTask UpsertCollectionAsync(RagCollectionRecord collection, CancellationToken cancellationToken = default)
            => inner.UpsertCollectionAsync(collection, cancellationToken);

        public ValueTask<bool> DeleteCollectionAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => inner.DeleteCollectionAsync(id, tenantId, cancellationToken);

        public ValueTask<RagDocumentRecord?> GetDocumentAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => inner.GetDocumentAsync(id, tenantId, cancellationToken);

        public ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsAsync(Guid collectionId, string tenantId, CancellationToken cancellationToken = default)
            => inner.ListDocumentsAsync(collectionId, tenantId, cancellationToken);

        public async ValueTask UpsertDocumentAsync(RagDocumentRecord document, CancellationToken cancellationToken = default)
        {
            if (FailUpsertOfStatus == document.Status)
            {
                throw new InvalidOperationException("Simulated catalog write failure.");
            }

            await inner.UpsertDocumentAsync(document, cancellationToken);
            if (StopAfterNextDocumentUpsert)
            {
                StopAfterNextDocumentUpsert = false;
                throw new InvalidOperationException("Simulated crash after the write.");
            }
        }

        public ValueTask<bool> DeleteDocumentAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => inner.DeleteDocumentAsync(id, tenantId, cancellationToken);

        public ValueTask<RagDocumentRecord?> TryClaimDocumentAsync(Guid id, string tenantId, string claimedBy, DateTimeOffset now, TimeSpan lease, CancellationToken cancellationToken = default)
            => inner.TryClaimDocumentAsync(id, tenantId, claimedBy, now, lease, cancellationToken);

        public ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsByStatusAsync(string tenantId, RagDocumentStatus status, int limit, CancellationToken cancellationToken = default)
            => inner.ListDocumentsByStatusAsync(tenantId, status, limit, cancellationToken);

        public async ValueTask<bool> RenewClaimAsync(Guid id, string tenantId, string claimedBy, DateTimeOffset expiresAt, int chunksDone, CancellationToken cancellationToken = default)
        {
            if (RenewalsToRefuse > 0)
            {
                RenewalsToRefuse--;
                return false;
            }

            if (chunksDone >= RefuseRenewalFromChunksDone)
            {
                return false;
            }

            RenewedChunksDone.Add(chunksDone);
            return await inner.RenewClaimAsync(id, tenantId, claimedBy, expiresAt, chunksDone, cancellationToken);
        }
    }
}
