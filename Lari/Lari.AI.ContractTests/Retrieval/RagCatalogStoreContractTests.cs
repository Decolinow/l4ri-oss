using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Retrieval;

/// <summary>
/// Behavioral contract every <see cref="IRagCatalogStore"/> must satisfy: lossless round trip of collections and
/// documents, tenant isolation (an upsert cannot take over another tenant's record), and a collection delete that removes
/// the collection's documents.
/// </summary>
public abstract class RagCatalogStoreContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly List<(Guid Id, string Tenant)> _collections = [];
    private readonly List<(Guid Id, string Tenant)> _documents = [];
    private IRagCatalogStore? _store;

    protected abstract Task<IRagCatalogStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public async ValueTask DisposeAsync()
    {
        if (_store is not null)
        {
            foreach (var (id, tenant) in _documents)
            {
                await TryAsync(async () => await _store.DeleteDocumentAsync(id, tenant));
            }

            foreach (var (id, tenant) in _collections)
            {
                await TryAsync(async () => await _store.DeleteCollectionAsync(id, tenant));
            }
        }

        await DisposeStoreAsync();
    }

    [Fact]
    public async Task Collection_RoundTripsEveryField()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var collection = Track(new RagCollectionRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenant,
            Name = "Handbook",
            Description = "Everything about the handbook",
            VectorStoreName = "qdrant-main",
            EmbeddingDimensions = 768,
            IsEnabled = false,
            CreatedAt = T0,
            UpdatedAt = T0.AddMinutes(5),
            HybridConfig = new HybridSearchConfig
            {
                VectorEnabled = true,
                KeywordEnabled = true,
                GraphEnabled = true,
                FusionType = FusionStrategyKind.WeightedLinear,
                RrfK = 30,
                WeightVector = 0.6,
                WeightKeyword = 0.3,
                WeightGraph = 0.1,
                MaxResults = 9,
                RerankerEnabled = true,
                RerankerKind = RerankerKind.Heuristic,
                RerankModelId = "rerank-model",
                HyDEEnabled = true,
                HyDECount = 2,
                GraphTimeoutMilliseconds = 900,
                MinScore = 0.35,
            },
            QueryLogEnabled = false,
            EmbeddingModuleName = "openrouter",
            EmbeddingModel = "text-embedding-3-large",
        });

        await store.UpsertCollectionAsync(collection, Ct);

        var loaded = await store.GetCollectionAsync(collection.Id, tenant, Ct);
        Assert.Equal(collection, loaded);
    }

    [Fact]
    public async Task GetCollection_WithAnotherTenant_ReturnsNull()
    {
        var store = RequireStore();
        var collection = Track(NewCollection(NewTenant()));
        await store.UpsertCollectionAsync(collection, Ct);

        Assert.Null(await store.GetCollectionAsync(collection.Id, NewTenant(), Ct));
    }

    [Fact]
    public async Task ListCollections_IsTenantScoped()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var other = NewTenant();
        await store.UpsertCollectionAsync(Track(NewCollection(tenant, "Beta")), Ct);
        await store.UpsertCollectionAsync(Track(NewCollection(tenant, "Alpha")), Ct);
        await store.UpsertCollectionAsync(Track(NewCollection(other, "Foreign")), Ct);

        var listed = await store.ListCollectionsAsync(tenant, Ct);

        Assert.Equal(["Alpha", "Beta"], listed.Select(c => c.Name));
        Assert.Equal(["Foreign"], (await store.ListCollectionsAsync(other, Ct)).Select(c => c.Name));
    }

    [Fact]
    public async Task UpsertCollection_ExistingIdWithAnotherTenant_DoesNotOverwrite()
    {
        var store = RequireStore();
        var owner = NewTenant();
        var intruder = NewTenant();
        var original = Track(NewCollection(owner, "Owner"));
        await store.UpsertCollectionAsync(original, Ct);

        try
        {
            await store.UpsertCollectionAsync(original with { TenantId = intruder, Name = "Intruder" }, Ct);
        }
        catch (UnauthorizedAccessException)
        {
            // Refusing the write is as good as ignoring it.
        }

        var kept = await store.GetCollectionAsync(original.Id, owner, Ct);
        Assert.NotNull(kept);
        Assert.Equal("Owner", kept.Name);
        Assert.Null(await store.GetCollectionAsync(original.Id, intruder, Ct));
    }

    [Fact]
    public async Task DeleteCollection_ReturnsTrueThenFalse()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var collection = Track(NewCollection(tenant));
        await store.UpsertCollectionAsync(collection, Ct);

        Assert.True(await store.DeleteCollectionAsync(collection.Id, tenant, Ct));
        Assert.False(await store.DeleteCollectionAsync(collection.Id, tenant, Ct));
        Assert.Null(await store.GetCollectionAsync(collection.Id, tenant, Ct));
    }

    [Fact]
    public async Task DeleteCollection_WithAnotherTenant_ReturnsFalse()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var collection = Track(NewCollection(tenant));
        var document = Track(NewDocument(tenant, collection.Id));
        await store.UpsertCollectionAsync(collection, Ct);
        await store.UpsertDocumentAsync(document, Ct);

        Assert.False(await store.DeleteCollectionAsync(collection.Id, NewTenant(), Ct));

        Assert.NotNull(await store.GetCollectionAsync(collection.Id, tenant, Ct));
        Assert.NotNull(await store.GetDocumentAsync(document.Id, tenant, Ct));
    }

    [Fact]
    public async Task DeleteCollection_RemovesTheCollectionsDocuments()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var collection = Track(NewCollection(tenant));
        var kept = Track(NewDocument(tenant, Guid.NewGuid()));
        var removed = Track(NewDocument(tenant, collection.Id));
        await store.UpsertCollectionAsync(collection, Ct);
        await store.UpsertDocumentAsync(removed, Ct);
        await store.UpsertDocumentAsync(kept, Ct);

        await store.DeleteCollectionAsync(collection.Id, tenant, Ct);

        Assert.Null(await store.GetDocumentAsync(removed.Id, tenant, Ct));
        Assert.Empty(await store.ListDocumentsAsync(collection.Id, tenant, Ct));
        Assert.NotNull(await store.GetDocumentAsync(kept.Id, tenant, Ct));
    }

    [Fact]
    public async Task ListDocumentSummaries_ReturnsTheListWithoutTheText()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var collectionId = Guid.NewGuid();
        var document = Track(NewDocument(tenant, collectionId) with { Content = "the whole text", ContentHash = "h", ChunkIds = ["c-0", "c-1"] });
        await store.UpsertDocumentAsync(document, Ct);
        await store.UpsertDocumentAsync(Track(NewDocument(NewTenant(), collectionId)), Ct);

        var summary = Assert.Single(await store.ListDocumentSummariesAsync(collectionId, tenant, Ct));

        Assert.Equal(document.Id, summary.Id);
        Assert.Equal(string.Empty, summary.Content);
        Assert.Equal("h", summary.ContentHash);
        Assert.Equal(["c-0", "c-1"], summary.ChunkIds);
        // The stored document keeps its text.
        Assert.Equal("the whole text", (await store.GetDocumentAsync(document.Id, tenant, Ct))!.Content);
    }

    [Fact]
    public async Task Document_WithAnUnfinishedUpdate_KeepsThePreviousVersionAndThePendingChunks()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var collectionId = Guid.NewGuid();
        var previous = NewDocument(tenant, collectionId) with { Content = "old text", ChunkIds = ["old-0"] };
        var document = Track(previous with
        {
            Content = "new text", ChunkIds = [], PreviousVersion = previous, PendingChunkIds = ["new-0", "new-1"]
        });
        await store.UpsertDocumentAsync(document, Ct);

        var loaded = (await store.GetDocumentAsync(document.Id, tenant, Ct))!;
        var summary = Assert.Single(await store.ListDocumentSummariesAsync(collectionId, tenant, Ct));

        Assert.Equal("old text", loaded.PreviousVersion!.Content);
        Assert.Equal(["old-0"], loaded.PreviousVersion.ChunkIds);
        Assert.Equal(["new-0", "new-1"], loaded.PendingChunkIds!);
        Assert.Equal(string.Empty, summary.PreviousVersion!.Content);
        Assert.Equal(["old-0"], summary.PreviousVersion.ChunkIds);
    }

    [Fact]
    public async Task Document_RoundTripsEveryField()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = Track(new RagDocumentRecord(
            Guid.NewGuid(),
            tenant,
            Guid.NewGuid(),
            "Policy",
            "The refund policy",
            ["legal", "refunds"],
            4,
            "policy.md",
            "text/markdown",
            "# Policy\nRefunds within 30 days.",
            RagDocumentStatus.Deleting,
            ["doc-0", "doc-1"],
            "boom",
            T0,
            T0.AddMinutes(2))
        {
            FileSizeBytes = 1234,
            LineCount = 56,
        });
        await store.UpsertDocumentAsync(document, Ct);

        var loaded = await store.GetDocumentAsync(document.Id, tenant, Ct);

        Assert.NotNull(loaded);
        Assert.Equal(document.Id, loaded.Id);
        Assert.Equal(tenant, loaded.TenantId);
        Assert.Equal(document.CollectionId, loaded.CollectionId);
        Assert.Equal("Policy", loaded.Title);
        Assert.Equal("The refund policy", loaded.Description);
        Assert.Equal(["legal", "refunds"], loaded.Tags);
        Assert.Equal(4, loaded.Importance);
        Assert.Equal("policy.md", loaded.FileName);
        Assert.Equal("text/markdown", loaded.ContentType);
        Assert.Equal("# Policy\nRefunds within 30 days.", loaded.Content);
        Assert.Equal(RagDocumentStatus.Deleting, loaded.Status);
        Assert.Equal(["doc-0", "doc-1"], loaded.ChunkIds);
        Assert.Equal("boom", loaded.Error);
        Assert.Equal(T0, loaded.CreatedAt);
        Assert.Equal(T0.AddMinutes(2), loaded.UpdatedAt);
        Assert.Equal(1234, loaded.FileSizeBytes);
        Assert.Equal(56, loaded.LineCount);
    }

    [Fact]
    public async Task ListDocuments_IsScopedToCollectionAndTenant()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var collectionA = Guid.NewGuid();
        var collectionB = Guid.NewGuid();
        var inA = Track(NewDocument(tenant, collectionA));
        var inB = Track(NewDocument(tenant, collectionB));
        var foreign = Track(NewDocument(NewTenant(), collectionA));
        await store.UpsertDocumentAsync(inA, Ct);
        await store.UpsertDocumentAsync(inB, Ct);
        await store.UpsertDocumentAsync(foreign, Ct);

        var listed = await store.ListDocumentsAsync(collectionA, tenant, Ct);

        Assert.Equal([inA.Id], listed.Select(d => d.Id));
    }

    [Fact]
    public async Task UpsertDocument_ExistingIdWithAnotherTenant_DoesNotOverwrite()
    {
        var store = RequireStore();
        var owner = NewTenant();
        var intruder = NewTenant();
        var original = Track(NewDocument(owner, Guid.NewGuid()));
        await store.UpsertDocumentAsync(original, Ct);

        try
        {
            await store.UpsertDocumentAsync(original with { TenantId = intruder, Title = "Intruder" }, Ct);
        }
        catch (UnauthorizedAccessException)
        {
            // Refusing the write is as good as ignoring it.
        }

        var kept = await store.GetDocumentAsync(original.Id, owner, Ct);
        Assert.NotNull(kept);
        Assert.Equal(original.Title, kept.Title);
        Assert.Null(await store.GetDocumentAsync(original.Id, intruder, Ct));
    }

    [Fact]
    public async Task GetDocument_UnknownId_ReturnsNull()
    {
        var store = RequireStore();

        Assert.Null(await store.GetDocumentAsync(Guid.NewGuid(), NewTenant(), Ct));
    }

    [Fact]
    public async Task DeleteDocument_UnknownId_ReturnsFalse()
    {
        var store = RequireStore();

        Assert.False(await store.DeleteDocumentAsync(Guid.NewGuid(), NewTenant(), Ct));
    }

    [Fact]
    public async Task DeleteDocument_ReturnsTrueThenFalse_AndAnotherTenantCannotDelete()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = Track(NewDocument(tenant, Guid.NewGuid()));
        await store.UpsertDocumentAsync(document, Ct);

        Assert.False(await store.DeleteDocumentAsync(document.Id, NewTenant(), Ct));
        Assert.NotNull(await store.GetDocumentAsync(document.Id, tenant, Ct));
        Assert.True(await store.DeleteDocumentAsync(document.Id, tenant, Ct));
        Assert.False(await store.DeleteDocumentAsync(document.Id, tenant, Ct));
    }

    [Fact]
    public async Task Document_RoundTripsTheIngestionStateFields()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = Track(NewDocument(tenant, Guid.NewGuid()) with
        {
            Status = RagDocumentStatus.Processing,
            ClaimedBy = "worker-1",
            ClaimExpiresAt = T0.AddMinutes(5),
            Attempt = 3,
            NextAttemptAt = T0.AddMinutes(10),
            ChunksTotal = 40,
            ChunksDone = 12,
            IndexingOptions = new ChunkingOptions
            {
                Strategy = ChunkingStrategyKind.SemanticSimilarity,
                MaxTokensPerChunk = 256,
                OverlapTokens = 16,
                SemanticBreakpointPercentile = 0.9,
            },
        });
        await store.UpsertDocumentAsync(document, Ct);

        var loaded = await store.GetDocumentAsync(document.Id, tenant, Ct);

        Assert.NotNull(loaded);
        Assert.Equal("worker-1", loaded.ClaimedBy);
        Assert.Equal(T0.AddMinutes(5), loaded.ClaimExpiresAt);
        Assert.Equal(3, loaded.Attempt);
        Assert.Equal(T0.AddMinutes(10), loaded.NextAttemptAt);
        Assert.Equal(40, loaded.ChunksTotal);
        Assert.Equal(12, loaded.ChunksDone);
        Assert.Equal(document.IndexingOptions, loaded.IndexingOptions);
    }

    [Fact]
    public async Task Document_StoredWithoutTheIngestionStateReadsWithDefaults()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = Track(NewDocument(tenant, Guid.NewGuid()));
        await store.UpsertDocumentAsync(document, Ct);

        var loaded = await store.GetDocumentAsync(document.Id, tenant, Ct);

        Assert.NotNull(loaded);
        Assert.Null(loaded.ClaimedBy);
        Assert.Null(loaded.ClaimExpiresAt);
        Assert.Equal(0, loaded.Attempt);
        Assert.Null(loaded.NextAttemptAt);
        Assert.Equal(0, loaded.ChunksTotal);
        Assert.Equal(0, loaded.ChunksDone);
        Assert.Null(loaded.IndexingOptions);
    }

    [Fact]
    public async Task TryClaimDocument_OnAProcessingDocument_SetsTheClaimAndPersistsIt()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = await SeedProcessingAsync(store, tenant);

        var claimed = await store.TryClaimDocumentAsync(
            document.Id, tenant, "worker-1", T0, TimeSpan.FromMinutes(2), Ct);

        Assert.NotNull(claimed);
        Assert.Equal("worker-1", claimed.ClaimedBy);
        Assert.Equal(T0.AddMinutes(2), claimed.ClaimExpiresAt);
        var stored = await store.GetDocumentAsync(document.Id, tenant, Ct);
        Assert.Equal("worker-1", stored!.ClaimedBy);
        Assert.Equal(T0.AddMinutes(2), stored.ClaimExpiresAt);
        Assert.Equal(RagDocumentStatus.Processing, stored.Status);
    }

    [Fact]
    public async Task TryClaimDocument_ConcurrentCallsOnTheSameDocument_ExactlyOneSucceeds()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = await SeedProcessingAsync(store, tenant);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(index => Task.Run(
            async () => await store.TryClaimDocumentAsync(
                document.Id, tenant, $"worker-{index}", T0, TimeSpan.FromMinutes(2), Ct),
            Ct)));

        var winner = Assert.Single(results, result => result is not null);
        var stored = await store.GetDocumentAsync(document.Id, tenant, Ct);
        Assert.Equal(winner!.ClaimedBy, stored!.ClaimedBy);
    }

    [Theory]
    [InlineData(RagDocumentStatus.Ready)]
    [InlineData(RagDocumentStatus.Failed)]
    [InlineData(RagDocumentStatus.Deleting)]
    public async Task TryClaimDocument_OnADocumentThatIsNotProcessing_ReturnsNull(RagDocumentStatus status)
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = Track(NewDocument(tenant, Guid.NewGuid()) with { Status = status });
        await store.UpsertDocumentAsync(document, Ct);

        Assert.Null(await store.TryClaimDocumentAsync(document.Id, tenant, "worker-1", T0, TimeSpan.FromMinutes(2), Ct));
        Assert.Null((await store.GetDocumentAsync(document.Id, tenant, Ct))!.ClaimedBy);
    }

    [Fact]
    public async Task TryClaimDocument_BeforeNextAttemptAt_ReturnsNullAndAfterwardsSucceeds()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = await SeedProcessingAsync(store, tenant, d => d with { NextAttemptAt = T0.AddMinutes(10) });

        Assert.Null(await store.TryClaimDocumentAsync(document.Id, tenant, "worker-1", T0, TimeSpan.FromMinutes(2), Ct));
        Assert.NotNull(await store.TryClaimDocumentAsync(
            document.Id, tenant, "worker-1", T0.AddMinutes(10), TimeSpan.FromMinutes(2), Ct));
    }

    [Fact]
    public async Task TryClaimDocument_ALiveLeaseBlocksOthersAndAnExpiredLeaseCanBeTaken()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = await SeedProcessingAsync(store, tenant);
        Assert.NotNull(await store.TryClaimDocumentAsync(document.Id, tenant, "worker-1", T0, TimeSpan.FromMinutes(2), Ct));

        Assert.Null(await store.TryClaimDocumentAsync(
            document.Id, tenant, "worker-2", T0.AddMinutes(1), TimeSpan.FromMinutes(2), Ct));
        var taken = await store.TryClaimDocumentAsync(
            document.Id, tenant, "worker-2", T0.AddMinutes(2), TimeSpan.FromMinutes(2), Ct);

        Assert.NotNull(taken);
        Assert.Equal("worker-2", taken.ClaimedBy);
        Assert.Equal(T0.AddMinutes(4), taken.ClaimExpiresAt);
    }

    [Fact]
    public async Task RenewClaim_WithTheWrongClaimant_ReturnsFalseAndChangesNothing()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = await SeedProcessingAsync(store, tenant);
        await store.TryClaimDocumentAsync(document.Id, tenant, "worker-1", T0, TimeSpan.FromMinutes(2), Ct);

        Assert.False(await store.RenewClaimAsync(document.Id, tenant, "worker-2", T0.AddMinutes(30), 7, Ct));

        var stored = await store.GetDocumentAsync(document.Id, tenant, Ct);
        Assert.Equal("worker-1", stored!.ClaimedBy);
        Assert.Equal(T0.AddMinutes(2), stored.ClaimExpiresAt);
        Assert.Equal(0, stored.ChunksDone);
    }

    [Fact]
    public async Task RenewClaim_WithTheRightClaimant_ExtendsTheLeaseAndStoresProgress()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = await SeedProcessingAsync(store, tenant);
        await store.TryClaimDocumentAsync(document.Id, tenant, "worker-1", T0, TimeSpan.FromMinutes(2), Ct);

        Assert.True(await store.RenewClaimAsync(document.Id, tenant, "worker-1", T0.AddMinutes(30), 7, Ct));

        var stored = await store.GetDocumentAsync(document.Id, tenant, Ct);
        Assert.Equal(T0.AddMinutes(30), stored!.ClaimExpiresAt);
        Assert.Equal(7, stored.ChunksDone);
        Assert.Equal("worker-1", stored.ClaimedBy);
    }

    [Fact]
    public async Task RenewClaim_WhenTheDocumentIsNoLongerProcessing_ReturnsFalse()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = await SeedProcessingAsync(store, tenant);
        await store.TryClaimDocumentAsync(document.Id, tenant, "worker-1", T0, TimeSpan.FromMinutes(2), Ct);
        var current = await store.GetDocumentAsync(document.Id, tenant, Ct);
        await store.UpsertDocumentAsync(current! with { Status = RagDocumentStatus.Ready }, Ct);

        Assert.False(await store.RenewClaimAsync(document.Id, tenant, "worker-1", T0.AddMinutes(30), 7, Ct));
    }

    [Fact]
    public async Task ClaimRenewAndListByStatus_AreTenantScoped()
    {
        var store = RequireStore();
        var owner = NewTenant();
        var other = NewTenant();
        var document = await SeedProcessingAsync(store, owner);

        Assert.Null(await store.TryClaimDocumentAsync(document.Id, other, "worker-1", T0, TimeSpan.FromMinutes(2), Ct));
        Assert.Null((await store.GetDocumentAsync(document.Id, owner, Ct))!.ClaimedBy);

        await store.TryClaimDocumentAsync(document.Id, owner, "worker-1", T0, TimeSpan.FromMinutes(2), Ct);
        Assert.False(await store.RenewClaimAsync(document.Id, other, "worker-1", T0.AddMinutes(30), 7, Ct));
        Assert.Equal(T0.AddMinutes(2), (await store.GetDocumentAsync(document.Id, owner, Ct))!.ClaimExpiresAt);

        Assert.Empty(await store.ListDocumentsByStatusAsync(other, RagDocumentStatus.Processing, 10, Ct));
        Assert.Single(await store.ListDocumentsByStatusAsync(owner, RagDocumentStatus.Processing, 10, Ct));
    }

    [Fact]
    public async Task ListDocumentsByStatus_ReturnsOnlyTheTenantsDocumentsOfThatStatusHonoringTheLimit()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var collectionA = Guid.NewGuid();
        var collectionB = Guid.NewGuid();
        var oldest = await SeedProcessingAsync(store, tenant, d => d with { CollectionId = collectionA, UpdatedAt = T0 });
        var middle = await SeedProcessingAsync(store, tenant, d => d with { CollectionId = collectionB, UpdatedAt = T0.AddMinutes(1) });
        await SeedProcessingAsync(store, tenant, d => d with { CollectionId = collectionA, UpdatedAt = T0.AddMinutes(2) });
        var ready = Track(NewDocument(tenant, collectionA));
        await store.UpsertDocumentAsync(ready, Ct);
        await SeedProcessingAsync(store, NewTenant());

        var firstTwo = await store.ListDocumentsByStatusAsync(tenant, RagDocumentStatus.Processing, 2, Ct);
        var all = await store.ListDocumentsByStatusAsync(tenant, RagDocumentStatus.Processing, 50, Ct);

        Assert.Equal([oldest.Id, middle.Id], firstTwo.Select(d => d.Id));
        Assert.Equal(3, all.Count);
        Assert.DoesNotContain(all, d => d.Id == ready.Id);
        Assert.Equal([ready.Id], (await store.ListDocumentsByStatusAsync(tenant, RagDocumentStatus.Ready, 50, Ct)).Select(d => d.Id));
    }

    [Fact]
    public async Task UpsertDocument_AnotherDocumentWithTheSameContentHashInTheCollection_ThrowsTheDuplicateNamingTheFirst()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var collectionId = Guid.NewGuid();
        var first = Track(NewDocument(tenant, collectionId) with { ContentHash = "hash-a" });
        await store.UpsertDocumentAsync(first, Ct);

        var duplicate = await Assert.ThrowsAsync<RagDuplicateDocumentException>(async () =>
            await store.UpsertDocumentAsync(Track(NewDocument(tenant, collectionId) with { ContentHash = "hash-a" }), Ct));

        Assert.Equal(first.Id, duplicate.ExistingDocumentId);
        Assert.Equal(first.Title, duplicate.ExistingTitle);
        Assert.Equal(collectionId, duplicate.CollectionId);
        Assert.Equal("hash-a", duplicate.ContentHash);
        Assert.Single(await store.ListDocumentsAsync(collectionId, tenant, Ct));
    }

    [Fact]
    public async Task UpsertDocument_ConcurrentUploadsOfTheSameContent_StoreExactlyOne()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var collectionId = Guid.NewGuid();
        var uploads = Enumerable.Range(0, 8)
            .Select(_ => Track(NewDocument(tenant, collectionId) with { ContentHash = "hash-race" }))
            .ToList();

        var accepted = await Task.WhenAll(uploads.Select(upload => Task.Run(
            async () =>
            {
                try
                {
                    await store.UpsertDocumentAsync(upload, Ct);
                    return true;
                }
                catch (RagDuplicateDocumentException)
                {
                    return false;
                }
            },
            Ct)));

        Assert.Single(accepted, stored => stored);
        Assert.Single(await store.ListDocumentsAsync(collectionId, tenant, Ct));
    }

    [Fact]
    public async Task UpsertDocument_TheSameHashInAnotherCollection_RewritingTheSameDocument_AndRowsWithoutAHash_AreAllowed()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var collectionId = Guid.NewGuid();
        var first = Track(NewDocument(tenant, collectionId) with { ContentHash = "hash-b" });
        await store.UpsertDocumentAsync(first, Ct);

        await store.UpsertDocumentAsync(Track(NewDocument(tenant, Guid.NewGuid()) with { ContentHash = "hash-b" }), Ct);
        await store.UpsertDocumentAsync(first with { Title = "Renamed", UpdatedAt = T0.AddMinutes(1) }, Ct);
        await store.UpsertDocumentAsync(Track(NewDocument(tenant, collectionId)), Ct);
        await store.UpsertDocumentAsync(Track(NewDocument(tenant, collectionId)), Ct);

        Assert.Equal("Renamed", (await store.GetDocumentAsync(first.Id, tenant, Ct))!.Title);
        Assert.Equal(3, (await store.ListDocumentsAsync(collectionId, tenant, Ct)).Count);
    }

    [Fact]
    public async Task UpsertDocument_AfterTheFirstDocumentIsDeleted_TheContentHashCanBeUsedAgain()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var collectionId = Guid.NewGuid();
        var first = Track(NewDocument(tenant, collectionId) with { ContentHash = "hash-c" });
        await store.UpsertDocumentAsync(first, Ct);
        Assert.True(await store.DeleteDocumentAsync(first.Id, tenant, Ct));

        await store.UpsertDocumentAsync(Track(NewDocument(tenant, collectionId) with { ContentHash = "hash-c" }), Ct);

        Assert.Single(await store.ListDocumentsAsync(collectionId, tenant, Ct));
    }

    private async Task<RagDocumentRecord> SeedProcessingAsync(
        IRagCatalogStore store,
        string tenant,
        Func<RagDocumentRecord, RagDocumentRecord>? configure = null)
    {
        var document = NewDocument(tenant, Guid.NewGuid()) with { Status = RagDocumentStatus.Processing };
        document = Track(configure is null ? document : configure(document));
        await store.UpsertDocumentAsync(document, Ct);
        return document;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewTenant() => $"tenant-{Guid.NewGuid():N}";

    private static RagCollectionRecord NewCollection(string tenant, string? name = null) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        Name = name ?? $"collection-{Guid.NewGuid():N}",
        VectorStoreName = "in-memory",
        CreatedAt = T0,
        UpdatedAt = T0,
    };

    private static RagDocumentRecord NewDocument(string tenant, Guid collectionId) => new(
        Guid.NewGuid(),
        tenant,
        collectionId,
        "Title",
        "Description",
        ["tag"],
        3,
        "file.txt",
        "text/plain",
        "content",
        RagDocumentStatus.Ready,
        [],
        null,
        T0,
        T0);

    private RagCollectionRecord Track(RagCollectionRecord collection)
    {
        _collections.Add((collection.Id, collection.TenantId));
        return collection;
    }

    private RagDocumentRecord Track(RagDocumentRecord document)
    {
        _documents.Add((document.Id, document.TenantId));
        return document;
    }

    private static async Task TryAsync(Func<Task<bool>> action)
    {
        try
        {
            await action();
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private IRagCatalogStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("The RAG catalog store is not available in this environment.");
        }

        return _store;
    }
}
