using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// The restart-safe ingestion recovery worker: claim and lease, retry with back-off, deletion and update
/// interplay, tenant isolation, the retry operation and the host switches. The clock is explicit, so no test sleeps for a
/// lease or a back-off; a restart is a second service constructed over the same stores.
/// </summary>
public sealed class RagIngestionWorkerTests
{
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";

    [Fact]
    public async Task Pass_FinishesADocumentWhoseClaimExpiredAndPutsItsChunksInTheStores()
    {
        var rig = new Rig(chunkCount: 3);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var stuck = await rig.SeedProcessingAsync(collection, claimedBy: "crashed-replica", claimExpiresAt: rig.Clock.GetUtcNow().AddSeconds(-1));

        var recovered = await rig.Worker(rig.NewService(), TenantA).RunPassAsync(Ct);

        Assert.Equal(1, recovered);
        var stored = (await rig.Catalog.GetDocumentAsync(stuck.Id, TenantA, Ct))!;
        Assert.Equal(RagDocumentStatus.Ready, stored.Status);
        Assert.Equal(3, stored.ChunkIds.Count);
        Assert.Null(stored.ClaimedBy);
        Assert.Equal(3, rig.Vectors.ChunkIdsOf(stuck.Id).Count);
        Assert.Equal(3, rig.Keyword.Ids.Count);
    }

    [Fact]
    public async Task Pass_DoesNotTouchADocumentWhoseClaimIsStillLive()
    {
        var rig = new Rig(chunkCount: 3);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var live = await rig.SeedProcessingAsync(collection, claimedBy: "other-replica", claimExpiresAt: rig.Clock.GetUtcNow().AddSeconds(60));

        var recovered = await rig.Worker(rig.NewService(), TenantA).RunPassAsync(Ct);

        Assert.Equal(0, recovered);
        Assert.Equal(live, await rig.Catalog.GetDocumentAsync(live.Id, TenantA, Ct));
        Assert.Empty(rig.Vectors.UpsertBatchSizes);
    }

    [Fact]
    public async Task Pass_DoesNotEmbedForASuspendedTenant()
    {
        var rig = new Rig(chunkCount: 3);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var stuck = await rig.SeedProcessingAsync(collection, claimedBy: "crashed-replica", claimExpiresAt: rig.Clock.GetUtcNow().AddSeconds(-1));

        var recovered = await rig.Worker(rig.NewService(), TenantStatus.Suspended, TenantA).RunPassAsync(Ct);

        Assert.Equal(0, recovered);
        Assert.Equal(stuck, await rig.Catalog.GetDocumentAsync(stuck.Id, TenantA, Ct));
        Assert.Empty(rig.Vectors.UpsertBatchSizes);
    }

    [Fact]
    public async Task TwoWorkersOverTheSameCatalog_IndexTheSameDocumentOnce()
    {
        var rig = new Rig(chunkCount: 5);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var document = await rig.SeedProcessingAsync(collection);
        var workerA = rig.Worker(rig.NewService(), TenantA);
        var workerB = rig.Worker(rig.NewService(), TenantA);

        var results = await Task.WhenAll(workerA.RunPassAsync(Ct), workerB.RunPassAsync(Ct));

        Assert.Equal(1, results.Sum());
        Assert.Equal(RagDocumentStatus.Ready, (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!.Status);
        Assert.Equal(5, rig.Vectors.ChunkIdsOf(document.Id).Count);
        Assert.Equal(5, rig.Vectors.UpsertBatchSizes.Sum());
    }

    [Fact]
    public async Task AFailingAttempt_BacksOffThenRetriesAndEndsFailedAtTheLimitWithoutLeavingChunks()
    {
        var rig = new Rig(chunkCount: 4);
        rig.Vectors.FailUpserts = true;
        var collection = await rig.SeedCollectionAsync(TenantA);
        var document = await rig.SeedProcessingAsync(collection);
        var worker = rig.Worker(rig.NewService(), TenantA);

        await worker.RunPassAsync(Ct);
        var first = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
        Assert.Equal(RagDocumentStatus.Processing, first.Status);
        Assert.Equal(1, first.Attempt);
        Assert.Equal(rig.Clock.GetUtcNow().AddSeconds(30), first.NextAttemptAt);
        Assert.Contains("Simulated vector store failure", first.Error);
        Assert.Null(first.ClaimedBy);

        // Backed off: the next pass at the same time leaves it alone.
        await worker.RunPassAsync(Ct);
        Assert.Equal(1, (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!.Attempt);

        rig.Clock.Advance(TimeSpan.FromSeconds(31));
        await worker.RunPassAsync(Ct);
        var second = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
        Assert.Equal(RagDocumentStatus.Processing, second.Status);
        Assert.Equal(2, second.Attempt);
        Assert.Equal(rig.Clock.GetUtcNow().AddSeconds(120), second.NextAttemptAt);

        rig.Clock.Advance(TimeSpan.FromSeconds(121));
        await worker.RunPassAsync(Ct);
        var last = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
        Assert.Equal(RagDocumentStatus.Failed, last.Status);
        Assert.Equal(3, last.Attempt);
        Assert.Contains("Simulated vector store failure", last.Error);
        Assert.Empty(rig.Vectors.ChunkIdsOf(document.Id));
        Assert.Empty(rig.Keyword.Ids);
    }

    [Fact]
    public async Task AStoreThatDropsTheWrites_NeverLeavesAReadyDocumentWithoutVectors()
    {
        var rig = new Rig(chunkCount: 4);
        rig.Vectors.DropWrites = true;
        var collection = await rig.SeedCollectionAsync(TenantA);
        var document = await rig.SeedProcessingAsync(collection);

        await rig.Worker(rig.NewService(), TenantA).RunPassAsync(Ct);

        var stored = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
        Assert.NotEqual(RagDocumentStatus.Ready, stored.Status);
        Assert.Contains("did not keep the chunks", stored.Error);
        Assert.Contains("4 of 4", stored.Error);
    }

    [Fact]
    public async Task ACollectionWhoseStoreLostItsVectors_IsReportedAndIndexedAgainFromTheCatalog()
    {
        var rig = new Rig(chunkCount: 3);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var lost = await rig.SeedProcessingAsync(collection);
        await rig.Worker(rig.NewService(), TenantA).RunPassAsync(Ct);
        var intact = await rig.SeedProcessingAsync(collection);
        await rig.Worker(rig.NewService(), TenantA).RunPassAsync(Ct);
        var service = rig.NewService();
        Assert.True((await service.CheckVectorsAsync(collection.Id, TenantA, Ct))!.IsComplete);

        // The store restarts without persistence: the catalog still lists both documents.
        rig.Vectors.Clear();
        var check = (await service.CheckVectorsAsync(collection.Id, TenantA, Ct))!;
        Assert.Equal(2, check.DocumentsChecked);
        Assert.Equivalent(new[] { lost.Id, intact.Id }, check.DocumentsMissingVectors, strict: false);

        var result = (await service.ReindexCollectionAsync(collection.Id, TenantA, cancellationToken: Ct))!;

        Assert.Equal(2, result.Requeued);
        Assert.Equal(2, result.Ready);
        Assert.Empty(result.Failed);
        Assert.Equal(3, rig.Vectors.ChunkIdsOf(lost.Id).Count);
        Assert.Equal(3, rig.Vectors.ChunkIdsOf(intact.Id).Count);
        Assert.True((await service.CheckVectorsAsync(collection.Id, TenantA, Ct))!.IsComplete);
    }

    [Fact]
    public async Task ReindexingOnlyTheMissing_LeavesAnIntactDocumentAloneUnlessAllAreAsked()
    {
        var rig = new Rig(chunkCount: 2);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var document = await rig.SeedProcessingAsync(collection);
        await rig.Worker(rig.NewService(), TenantA).RunPassAsync(Ct);
        var service = rig.NewService();
        var batchesBefore = rig.Vectors.UpsertBatchSizes.Count;

        var untouched = (await service.ReindexCollectionAsync(collection.Id, TenantA, missingOnly: true, Ct))!;
        Assert.Equal(1, untouched.DocumentsChecked);
        Assert.Equal(0, untouched.Requeued);
        Assert.Equal(batchesBefore, rig.Vectors.UpsertBatchSizes.Count);

        var all = (await service.ReindexCollectionAsync(collection.Id, TenantA, missingOnly: false, Ct))!;
        Assert.Equal(1, all.Requeued);
        Assert.Equal(1, all.Ready);
        Assert.Equal(2, rig.Vectors.ChunkIdsOf(document.Id).Count);
    }

    [Fact]
    public async Task CheckingAndReindexing_AnUnknownOrForeignCollectionIsNull()
    {
        var rig = new Rig(chunkCount: 2);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var service = rig.NewService();

        Assert.Null(await service.CheckVectorsAsync(Guid.NewGuid(), TenantA, Ct));
        Assert.Null(await service.CheckVectorsAsync(collection.Id, TenantB, Ct));
        Assert.Null(await service.ReindexCollectionAsync(collection.Id, TenantB, cancellationToken: Ct));
    }

    [Fact]
    public async Task IngestionCounters_RetryFailureAndRecovery_CarryNoTenantTag()
    {
        var measurements = new List<(string Instrument, long Value, string[] TagKeys, string[] TagValues)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name.StartsWith("rag.ingest.", StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var array = tags.ToArray();
            lock (measurements) measurements.Add((instrument.Name, value, [.. array.Select(t => t.Key)], [.. array.Select(t => t.Value?.ToString() ?? string.Empty)]));
        });
        listener.Start();

        // Fails twice (retried), then at the limit ends Failed (failed_permanent).
        var failing = new Rig(chunkCount: 2);
        failing.Vectors.FailUpserts = true;
        var failingCollection = await failing.SeedCollectionAsync("tenant-metric-failing");
        await failing.SeedProcessingAsync(failingCollection);
        var worker = failing.Worker(failing.NewService(), "tenant-metric-failing");
        await worker.RunPassAsync(Ct);
        failing.Clock.Advance(TimeSpan.FromSeconds(31));
        await worker.RunPassAsync(Ct);
        failing.Clock.Advance(TimeSpan.FromSeconds(121));
        await worker.RunPassAsync(Ct);

        // A claim that expired is finished (recovered).
        var healthy = new Rig(chunkCount: 2);
        var healthyCollection = await healthy.SeedCollectionAsync("tenant-metric-healthy");
        await healthy.SeedProcessingAsync(healthyCollection, claimedBy: "crashed-replica", claimExpiresAt: healthy.Clock.GetUtcNow().AddSeconds(-1));
        await healthy.Worker(healthy.NewService(), "tenant-metric-healthy").RunPassAsync(Ct);

        (string Instrument, long Value, string[] TagKeys, string[] TagValues)[] seen;
        lock (measurements) seen = [.. measurements];
        Assert.Contains(seen, m => m.Instrument == "rag.ingest.retried");
        Assert.Contains(seen, m => m.Instrument == "rag.ingest.failed_permanent");
        Assert.Contains(seen, m => m.Instrument == "rag.ingest.recovered");
        // A tenant is never a metric label: no tag at all (the outcome counter has only its outcome), and no tenant id as a value.
        Assert.All(seen.Where(m => m.Instrument != "rag.ingest.documents"), m => Assert.Empty(m.TagKeys));
        Assert.All(seen, m => Assert.DoesNotContain(m.TagValues, v => v.Contains("tenant-metric", StringComparison.Ordinal)));
        // The document that ended Failed and the one that was recovered each count once, by outcome; the retries between are not outcomes.
        Assert.All(seen.Where(m => m.Instrument == "rag.ingest.documents"), m => Assert.Equal(["outcome"], m.TagKeys));
        Assert.Contains(seen, m => m.Instrument == "rag.ingest.documents" && m.TagValues.SequenceEqual(["failed"]));
        Assert.Contains(seen, m => m.Instrument == "rag.ingest.documents" && m.TagValues.SequenceEqual(["ready"]));
        Assert.Contains(seen, m => m.Instrument == "rag.ingest.chunks" && m.Value == 2);
    }

    [Fact]
    public async Task ARetriedAttemptThatSucceeds_EndsReadyWithOneChunkSet()
    {
        var rig = new Rig(chunkCount: 4);
        rig.Vectors.FailUpserts = true;
        var collection = await rig.SeedCollectionAsync(TenantA);
        var document = await rig.SeedProcessingAsync(collection);
        var worker = rig.Worker(rig.NewService(), TenantA);
        await worker.RunPassAsync(Ct);
        rig.Vectors.FailUpserts = false;
        rig.Clock.Advance(TimeSpan.FromSeconds(31));

        var recovered = await worker.RunPassAsync(Ct);

        Assert.Equal(1, recovered);
        Assert.Equal(RagDocumentStatus.Ready, (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!.Status);
        Assert.Equal(4, rig.Vectors.ChunkIdsOf(document.Id).Count);
    }

    [Fact]
    public async Task AProviderThatIsNotConfigured_FailsTheDocumentAtOnceWithTheClearReason()
    {
        var rig = new Rig(chunkCount: 4);
        rig.Vectors.UpsertFailure = new ModuleNotConfiguredException("openrouter", ["ApiKey"]);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var document = await rig.SeedProcessingAsync(collection);

        await rig.Worker(rig.NewService(), TenantA).RunPassAsync(Ct);

        var stored = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
        Assert.Equal(RagDocumentStatus.Failed, stored.Status);
        Assert.Equal(1, stored.Attempt);
        Assert.Equal("The provider openrouter is enabled but not configured: set ApiKey in Admin > Modules", stored.Error);
        Assert.False(RagIngestionRunner.IsRetryable(new ModuleNotConfiguredException("openrouter", ["ApiKey"])));
    }

    [Fact]
    public async Task ADocumentWithNoIndexableContent_FailsAfterTheFirstAttempt()
    {
        var rig = new Rig(chunkCount: 0);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var document = await rig.SeedProcessingAsync(collection);

        await rig.Worker(rig.NewService(), TenantA).RunPassAsync(Ct);

        var stored = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
        Assert.Equal(RagDocumentStatus.Failed, stored.Status);
        Assert.Equal(1, stored.Attempt);
        Assert.Equal("The document has no indexable content.", stored.Error);
    }

    [Fact]
    public async Task ADocumentDeletedWhileABatchRuns_IsNeverMovedBackToReadyAndTheReconcilerRemovesItsData()
    {
        var rig = new Rig(chunkCount: 130);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var document = await rig.SeedProcessingAsync(collection);
        var service = rig.NewService();
        rig.Vectors.AfterUpsert = async () =>
        {
            // The administrator deletes the document while the first batch is being written.
            var current = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
            await rig.Catalog.UpsertDocumentAsync(current with { Status = RagDocumentStatus.Deleting }, Ct);
            rig.Vectors.AfterUpsert = null;
        };

        var recovered = await rig.Worker(service, TenantA).RunPassAsync(Ct);

        Assert.Equal(0, recovered);
        Assert.Equal(RagDocumentStatus.Deleting, (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!.Status);
        Assert.Single(rig.Vectors.UpsertBatchSizes);

        await service.ReconcileDeletionsAsync(TenantA, Ct);

        Assert.Null(await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct));
        Assert.Empty(rig.Vectors.ChunkIdsOf(document.Id));
    }

    [Fact]
    public async Task ARestartAfterACrashOfTheSynchronousAdd_ResumesTheDocumentOnceTheLeaseHasExpired()
    {
        var rig = new Rig(chunkCount: 3);
        var collection = await rig.SeedCollectionAsync(TenantA);
        rig.Catalog.StopAfterNextDocumentUpsert = true;

        // The first process dies right after it wrote the document (Processing, claimed for the lease).
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.NewService().AddDocumentAsync(
            collection.Id, TenantA, new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "content"), Ct).AsTask());
        var stuck = Assert.Single(await rig.Catalog.ListDocumentsAsync(collection.Id, TenantA, Ct));
        Assert.Equal(RagDocumentStatus.Processing, stuck.Status);
        Assert.NotNull(stuck.ClaimedBy);

        // The restarted process: a second service over the same stores. The lease protects the document at first.
        var restarted = rig.Worker(rig.NewService(), TenantA);
        Assert.Equal(0, await restarted.RunPassAsync(Ct));
        rig.Clock.Advance(TimeSpan.FromSeconds(121));
        Assert.Equal(1, await restarted.RunPassAsync(Ct));

        Assert.Equal(RagDocumentStatus.Ready, (await rig.Catalog.GetDocumentAsync(stuck.Id, TenantA, Ct))!.Status);
        Assert.Equal(3, rig.Vectors.ChunkIdsOf(stuck.Id).Count);
    }

    [Fact]
    public async Task ACancelledPass_ReleasesTheClaimAndLeavesTheDocumentProcessingWithoutCountingAnAttempt()
    {
        var rig = new Rig(chunkCount: 130);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var document = await rig.SeedProcessingAsync(collection);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        rig.Vectors.AfterUpsert = () =>
        {
            shutdown.Cancel();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => rig.Worker(rig.NewService(), TenantA).RunPassAsync(shutdown.Token));

        var stored = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
        Assert.Equal(RagDocumentStatus.Processing, stored.Status);
        Assert.Null(stored.ClaimedBy);
        Assert.Equal(0, stored.Attempt);
        Assert.Null(stored.NextAttemptAt);

        rig.Vectors.AfterUpsert = null;
        Assert.Equal(1, await rig.Worker(rig.NewService(), TenantA).RunPassAsync(Ct));
        Assert.Equal(130, rig.Vectors.ChunkIdsOf(document.Id).Count);
    }

    [Fact]
    public async Task AnIngestionThatOutlastsTheLease_KeepsItsClaimAliveWithATimer()
    {
        var rig = new Rig(chunkCount: 2, TimeProvider.System);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var document = await rig.SeedProcessingAsync(collection);
        rig.Vectors.UpsertDelay = TimeSpan.FromMilliseconds(900);
        var service = rig.NewService(new RagIngestionOptions { Lease = TimeSpan.FromMilliseconds(300) });
        var before = rig.Catalog.RenewedChunksDone.Count;

        var recovered = await rig.Worker(service, TenantA).RunPassAsync(Ct);

        Assert.Equal(1, recovered);
        // Without the timer the only renewals are the guards and the one after the batch (4); the timer adds more.
        Assert.True(rig.Catalog.RenewedChunksDone.Count - before > 4, $"{rig.Catalog.RenewedChunksDone.Count - before} renewals.");
        Assert.Equal(RagDocumentStatus.Ready, (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!.Status);
    }

    [Fact]
    public async Task ARecoveryPassForOneTenant_NeverClaimsAnotherTenantsDocuments()
    {
        var rig = new Rig(chunkCount: 2);
        var collectionA = await rig.SeedCollectionAsync(TenantA);
        var collectionB = await rig.SeedCollectionAsync(TenantB);
        var documentA = await rig.SeedProcessingAsync(collectionA);
        var documentB = await rig.SeedProcessingAsync(collectionB);

        var recovered = await rig.NewService().RecoverIngestionAsync(TenantA, Ct);

        Assert.Equal(1, recovered);
        Assert.Equal(RagDocumentStatus.Ready, (await rig.Catalog.GetDocumentAsync(documentA.Id, TenantA, Ct))!.Status);
        var untouched = (await rig.Catalog.GetDocumentAsync(documentB.Id, TenantB, Ct))!;
        Assert.Equal(documentB, untouched);
        Assert.Null(await rig.Catalog.GetDocumentAsync(documentB.Id, TenantA, Ct));
    }

    [Fact]
    public async Task ATenantWhoseStorageModuleIsOff_FailsItsDocumentWithoutBlockingTheOtherTenants()
    {
        var rig = new Rig(chunkCount: 2);
        var collectionA = await rig.SeedCollectionAsync(TenantA);
        var collectionB = await rig.SeedCollectionAsync(TenantB);
        var documentB = await rig.SeedProcessingAsync(collectionB);
        var documentA = await rig.SeedProcessingAsync(collectionA);
        var resolver = new TenantRefusingResolver(rig.Vectors, TenantB);

        var recovered = await rig.Worker(rig.NewService(vectorStoreResolver: resolver), TenantB, TenantA).RunPassAsync(Ct);

        Assert.Equal(1, recovered);
        var failed = (await rig.Catalog.GetDocumentAsync(documentB.Id, TenantB, Ct))!;
        Assert.Equal(RagDocumentStatus.Failed, failed.Status);
        Assert.Contains("is not enabled", failed.Error);
        Assert.Equal(1, failed.Attempt);
        Assert.Equal(RagDocumentStatus.Ready, (await rig.Catalog.GetDocumentAsync(documentA.Id, TenantA, Ct))!.Status);
    }

    [Fact]
    public async Task WithTheModuleGatedCatalog_ADisabledTenantStaysProcessingAndTheOthersProceed()
    {
        var rig = new Rig(chunkCount: 2);
        var collectionA = await rig.SeedCollectionAsync(TenantA);
        var collectionB = await rig.SeedCollectionAsync(TenantB);
        var documentB = await rig.SeedProcessingAsync(collectionB);
        var documentA = await rig.SeedProcessingAsync(collectionA);
        var registry = new InMemoryModuleRegistry([new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(new ModuleEnablementRecord(TenantA, "qdrant", true, DateTimeOffset.UtcNow, "test"), Ct);
        var gated = new ModuleGatedRagCatalogStore(rig.Catalog, registry, enablement);

        var recovered = await rig.Worker(rig.NewService(catalog: gated), TenantB, TenantA).RunPassAsync(Ct);

        // The gated catalog refuses every write of a tenant whose storage module is off, including a Failed state, so the
        // document waits Processing until the module is enabled again; the other tenant is not held up.
        Assert.Equal(1, recovered);
        Assert.Equal(RagDocumentStatus.Processing, (await rig.Catalog.GetDocumentAsync(documentB.Id, TenantB, Ct))!.Status);
        Assert.Equal(RagDocumentStatus.Ready, (await rig.Catalog.GetDocumentAsync(documentA.Id, TenantA, Ct))!.Status);
    }

    [Fact]
    public async Task RetryDocument_PutsAFailedDocumentBackToProcessingAndTheNextPassIndexesIt()
    {
        var rig = new Rig(chunkCount: 2);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var failed = (await rig.SeedProcessingAsync(collection)) with
        {
            Status = RagDocumentStatus.Failed,
            Error = "old error",
            Attempt = 3,
            NextAttemptAt = rig.Clock.GetUtcNow().AddHours(1)
        };
        await rig.Catalog.UpsertDocumentAsync(failed, Ct);
        var service = rig.NewService();

        var retried = await service.RetryDocumentAsync(failed.Id, TenantA, Ct);

        Assert.Equal(RagDocumentStatus.Processing, retried!.Status);
        Assert.Equal(0, retried.Attempt);
        Assert.Null(retried.Error);
        Assert.Null(retried.NextAttemptAt);
        Assert.Equal(1, await rig.Worker(service, TenantA).RunPassAsync(Ct));
        Assert.Equal(RagDocumentStatus.Ready, (await rig.Catalog.GetDocumentAsync(failed.Id, TenantA, Ct))!.Status);
    }

    [Fact]
    public async Task RetryDocument_RefusesANonFailedDocumentAndHidesAnotherTenantsDocument()
    {
        var rig = new Rig(chunkCount: 2);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var ready = (await rig.SeedProcessingAsync(collection)) with { Status = RagDocumentStatus.Ready };
        await rig.Catalog.UpsertDocumentAsync(ready, Ct);
        var service = rig.NewService();

        var exception = await Assert.ThrowsAsync<RagDocumentNotRetryableException>(
            () => service.RetryDocumentAsync(ready.Id, TenantA, Ct).AsTask());
        Assert.Equal(RagDocumentStatus.Ready, exception.Status);
        Assert.Null(await service.RetryDocumentAsync(ready.Id, TenantB, Ct));
        Assert.Null(await service.RetryDocumentAsync(Guid.NewGuid(), TenantA, Ct));
    }

    [Fact]
    public async Task RetryDocument_OnACatalogWithoutClaims_IsRefusedBecauseNothingCouldPickTheDocumentUp()
    {
        var rig = new Rig(chunkCount: 2);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var failed = (await rig.SeedProcessingAsync(collection)) with { Status = RagDocumentStatus.Failed, Error = "old" };
        await rig.Inner.UpsertDocumentAsync(failed, Ct);
        var service = rig.NewService(catalog: new NoClaimCatalog(rig.Inner));

        await Assert.ThrowsAsync<NotSupportedException>(() => service.RetryDocumentAsync(failed.Id, TenantA, Ct).AsTask());

        Assert.Equal(RagDocumentStatus.Failed, (await rig.Catalog.GetDocumentAsync(failed.Id, TenantA, Ct))!.Status);
    }

    [Fact]
    public async Task ACatalogWithoutClaims_StillAcceptsUploadsAndTheWorkerLogsAndStops()
    {
        var rig = new Rig(chunkCount: 2);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var noClaims = new NoClaimCatalog(rig.Inner);
        var service = rig.NewService(catalog: noClaims);

        var added = await service.AddDocumentAsync(
            collection.Id, TenantA, new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "content"), Ct);
        Assert.Equal(RagDocumentStatus.Ready, added.Status);
        Assert.Null((await noClaims.GetDocumentAsync(added.Id, TenantA, Ct))!.ClaimedBy);

        var worker = rig.Worker(service, TenantA);
        await Assert.ThrowsAsync<NotSupportedException>(() => worker.RunPassAsync(Ct));
        await worker.StartAsync(Ct);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task OneFailingTenantDoesNotStopTheOtherTenantsOfThePass()
    {
        var rig = new Rig(chunkCount: 2);
        var collectionB = await rig.SeedCollectionAsync(TenantB);
        var documentB = await rig.SeedProcessingAsync(collectionB);
        var service = new FailingForTenantService(rig.NewService(), TenantA);

        var recovered = await rig.Worker(service, TenantA, TenantB).RunPassAsync(Ct);

        Assert.Equal(1, recovered);
        Assert.Equal(RagDocumentStatus.Ready, (await rig.Catalog.GetDocumentAsync(documentB.Id, TenantB, Ct))!.Status);
    }

    [Fact]
    public async Task AWakeRequest_RunsAPassWithoutWaitingForThePollInterval()
    {
        var rig = new Rig(chunkCount: 2);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var worker = new RagIngestionWorker(
            rig.NewService(), await rig.TenantsAsync(TenantA), NullLogger<RagIngestionWorker>.Instance, TimeSpan.FromHours(1));
        await worker.StartAsync(Ct);
        try
        {
            await Task.Delay(200, Ct);
            var document = await rig.SeedProcessingAsync(collection);

            worker.Wake();

            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while ((await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!.Status != RagDocumentStatus.Ready
                && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(25, Ct);
            }

            Assert.Equal(RagDocumentStatus.Ready, (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!.Status);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BackgroundAdd_StoresTheDocumentProcessingWithoutTouchingTheStoresAndTheWorkerIndexesIt()
    {
        var rig = new Rig(chunkCount: 3);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var service = rig.NewService(new RagIngestionOptions { Background = true });
        var options = new ChunkingOptions { MaxTokensPerChunk = 128, OverlapTokens = 8 };

        var queued = await service.AddDocumentAsync(
            collection.Id, TenantA, new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "the content"), options, Ct);

        Assert.Equal(RagDocumentStatus.Processing, queued.Status);
        Assert.Empty(queued.ChunkIds);
        Assert.Null(queued.ClaimedBy);
        Assert.Empty(rig.Vectors.UpsertBatchSizes);
        Assert.Empty(rig.Keyword.Ids);
        var stored = (await rig.Catalog.GetDocumentAsync(queued.Id, TenantA, Ct))!;
        Assert.Equal("the content", stored.Content);
        Assert.Equal(options, stored.IndexingOptions);

        Assert.Equal(1, await rig.Worker(service, TenantA).RunPassAsync(Ct));

        var indexed = (await rig.Catalog.GetDocumentAsync(queued.Id, TenantA, Ct))!;
        Assert.Equal(RagDocumentStatus.Ready, indexed.Status);
        Assert.Equal(3, rig.Vectors.ChunkIdsOf(queued.Id).Count);
        Assert.Equal(3, indexed.ChunksTotal);
    }

    [Fact]
    public async Task BackgroundAdd_WithTheSwitchOffOrWithoutTheWorker_StaysSynchronous()
    {
        var rig = new Rig(chunkCount: 2);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var command = new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "content");

        var off = await rig.NewService().AddDocumentAsync(collection.Id, TenantA, command, Ct);
        var withoutWorker = await rig.NewService(new RagIngestionOptions { Background = true, RecoveryEnabled = false })
            .AddDocumentAsync(collection.Id, TenantA, command with { Content = "content two" }, Ct);

        Assert.Equal(RagDocumentStatus.Ready, off.Status);
        Assert.Equal(RagDocumentStatus.Ready, withoutWorker.Status);
        Assert.Equal(2, rig.Vectors.ChunkIdsOf(off.Id).Count);
    }

    [Fact]
    public async Task BackgroundAdd_OnACatalogWithoutClaims_FallsBackToSynchronousIndexing()
    {
        var rig = new Rig(chunkCount: 2);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var service = rig.NewService(new RagIngestionOptions { Background = true }, catalog: new NoClaimCatalog(rig.Inner));

        var added = await service.AddDocumentAsync(
            collection.Id, TenantA, new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "content"), Ct);

        Assert.Equal(RagDocumentStatus.Ready, added.Status);
    }

    [Fact]
    public async Task BackgroundImport_ReportsEveryFileQueuedAndAMalformedFileStillFails()
    {
        var rig = new Rig(chunkCount: 2);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var service = rig.NewService(new RagIngestionOptions { Background = true });
        var import = new DefaultImportDocumentsService(service, []);

        var results = await import.ImportAsync(
            collection.Id,
            TenantA,
            [
                new RagImportItem("a.txt", "text/plain", "first", 5, ContentAlreadyExtracted: true),
                new RagImportItem("b.txt", "text/plain", "second", 6, ContentAlreadyExtracted: true),
                new RagImportItem("c.xyz", "text/plain", "third", 5, ContentAlreadyExtracted: true)
            ],
            new ChunkingOptions(),
            Ct);

        Assert.Equal(
            [RagDocumentStatus.Processing, RagDocumentStatus.Processing, null],
            results.Select(result => result.Status));
        Assert.All(results.Take(2), result =>
        {
            Assert.True(result.Succeeded);
            Assert.NotNull(result.DocumentId);
            Assert.Equal(0, result.ChunkCount);
        });
        Assert.False(results[2].Succeeded);
        Assert.Empty(rig.Vectors.UpsertBatchSizes);
        Assert.Equal(2, await rig.Worker(service, TenantA).RunPassAsync(Ct));
    }

    [Fact]
    public async Task ABackgroundUpload_WakesTheWorkerWithoutWaitingForThePollInterval()
    {
        var rig = new Rig(chunkCount: 2);
        var collection = await rig.SeedCollectionAsync(TenantA);
        using var signal = new RagIngestionSignal();
        var service = rig.NewService(new RagIngestionOptions { Background = true }, signal: signal);
        var worker = new RagIngestionWorker(
            service, await rig.TenantsAsync(TenantA), NullLogger<RagIngestionWorker>.Instance, TimeSpan.FromHours(1), signal);
        await worker.StartAsync(Ct);
        try
        {
            await Task.Delay(200, Ct);

            var queued = await service.AddDocumentAsync(
                collection.Id, TenantA, new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "content"), Ct);

            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while ((await rig.Catalog.GetDocumentAsync(queued.Id, TenantA, Ct))!.Status != RagDocumentStatus.Ready
                && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(25, Ct);
            }

            Assert.Equal(RagDocumentStatus.Ready, (await rig.Catalog.GetDocumentAsync(queued.Id, TenantA, Ct))!.Status);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ADocumentBeingIngested_ReportsChunksDoneAndTotalThroughTheCatalog()
    {
        var rig = new Rig(chunkCount: 130);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var document = await rig.SeedProcessingAsync(collection);
        var observed = new List<(int Done, int Total)>();
        rig.Vectors.AfterUpsert = async () =>
        {
            var current = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
            observed.Add((current.ChunksDone, current.ChunksTotal));
        };

        await rig.Worker(rig.NewService(), TenantA).RunPassAsync(Ct);

        // The batch is written before its progress is recorded, so a poll during batch n sees the progress of batch n - 1.
        Assert.Equal([(0, 130), (64, 130), (128, 130)], observed);
        var done = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
        Assert.Equal((130, 130), (done.ChunksDone, done.ChunksTotal));
    }

    [Fact]
    public void Options_BindTheDocumentedKeysAndFallBackOnInvalidValues()
    {
        var defaults = RagIngestionOptions.FromConfiguration(new ConfigurationBuilder().Build());
        Assert.True(defaults.RecoveryEnabled);
        Assert.Equal(TimeSpan.FromSeconds(120), defaults.Lease);
        Assert.Equal(TimeSpan.FromSeconds(15), defaults.PollInterval);
        Assert.Equal(3, defaults.MaxAttempts);
        Assert.Equal([30, 120, 600], defaults.Backoff.Select(value => (int)value.TotalSeconds));

        var custom = RagIngestionOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Rag:Ingestion:Recovery:Enabled"] = "false",
                ["Rag:Ingestion:Background"] = "true",
                ["Rag:Ingestion:LeaseSeconds"] = "30",
                ["Rag:Ingestion:PollSeconds"] = "5",
                ["Rag:Ingestion:MaxAttempts"] = "5",
                ["Rag:Ingestion:BackoffSeconds"] = "1, 2"
            }).Build());
        Assert.False(custom.RecoveryEnabled);
        Assert.True(custom.Background);
        Assert.False(custom.BackgroundEnabled);
        Assert.False(defaults.Background);
        Assert.Equal(TimeSpan.FromSeconds(30), custom.Lease);
        Assert.Equal(TimeSpan.FromSeconds(5), custom.PollInterval);
        Assert.Equal(5, custom.MaxAttempts);
        Assert.Equal(TimeSpan.FromSeconds(2), custom.BackoffFor(2));
        Assert.Equal(TimeSpan.FromSeconds(2), custom.BackoffFor(9));

        var invalid = RagIngestionOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Rag:Ingestion:LeaseSeconds"] = "0",
                ["Rag:Ingestion:MaxAttempts"] = "0",
                ["Rag:Ingestion:BackoffSeconds"] = "a,b"
            }).Build());
        Assert.Equal(TimeSpan.FromSeconds(120), invalid.Lease);
        Assert.Equal(1, invalid.MaxAttempts);
        Assert.Equal([30, 120, 600], invalid.Backoff.Select(value => (int)value.TotalSeconds));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheWorkerIsRegisteredUnlessRecoveryIsDisabled(bool enabled)
    {
        var services = new ServiceCollection();

        services.AddLariRetrievalRuntimeServices(ingestionOptions: new RagIngestionOptions { RecoveryEnabled = enabled });

        var withoutWorker = new ServiceCollection();
        withoutWorker.AddLariRetrievalRuntimeServices(ingestionOptions: new RagIngestionOptions { RecoveryEnabled = false });

        Assert.Equal(enabled, services.Any(descriptor => descriptor.ServiceType == typeof(RagIngestionWorker)));
        Assert.Equal(
            enabled ? 1 : 0,
            services.Count(descriptor => descriptor.ServiceType == typeof(IHostedService))
                - withoutWorker.Count(descriptor => descriptor.ServiceType == typeof(IHostedService)));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnUpdateStoppedHalfway_KeepsThePreviousVersionWhileTheWorkerRetriesAndRestoresItWhenTheRetriesEnd()
    {
        var (rig, service, document, oldChunks) = await UpdateStoppedHalfwayAsync();
        var worker = rig.Worker(service, TenantA);
        rig.Vectors.FailUpserts = true;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await worker.RunPassAsync(Ct);
            Assert.Equal(oldChunks, rig.Vectors.ChunkIdsOf(document.Id).Order());
            rig.Clock.Advance(TimeSpan.FromHours(1));
        }

        var restored = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
        Assert.Equal(RagDocumentStatus.Ready, restored.Status);
        Assert.Equal("first text", restored.Content);
        Assert.Equal("update_failed", restored.Warning);
        Assert.Equal(oldChunks, restored.ChunkIds.Order());
        Assert.Null(restored.PreviousVersion);
        Assert.Null(restored.PendingChunkIds);
    }

    [Fact]
    public async Task AnUpdateStoppedHalfway_IsFinishedByTheWorkerWhichThenRemovesThePreviousVersion()
    {
        var (rig, service, document, oldChunks) = await UpdateStoppedHalfwayAsync();

        await rig.Worker(service, TenantA).RunPassAsync(Ct);

        var replaced = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
        Assert.Equal(RagDocumentStatus.Ready, replaced.Status);
        Assert.Equal("second text", replaced.Content);
        Assert.Null(replaced.PreviousVersion);
        Assert.Null(replaced.PendingChunkIds);
        Assert.Equal(replaced.ChunkIds.Order(), rig.Vectors.ChunkIdsOf(document.Id).Order());
        Assert.Empty(replaced.ChunkIds.Intersect(oldChunks));
        Assert.Equal(replaced.ChunkIds.Order(), rig.Keyword.Ids.Order());
    }

    [Fact]
    public async Task DeletingADocumentWithAnUnfinishedUpdate_RemovesBothVersions()
    {
        var (rig, service, document, _) = await UpdateStoppedHalfwayAsync();

        Assert.True(await service.DeleteDocumentAsync(document.Id, TenantA, Ct));

        Assert.Empty(rig.Vectors.ChunkIdsOf(document.Id));
        Assert.Empty(rig.Keyword.Ids);
    }

    // A Ready document whose update was stopped (a shutdown) after the new chunks were sent to the store.
    private static async Task<(Rig Rig, DefaultRagManagementService Service, RagDocumentRecord Document, string[] OldChunks)> UpdateStoppedHalfwayAsync()
    {
        var rig = new Rig(chunkCount: 3);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var service = rig.NewService();
        var document = await service.AddDocumentAsync(
            collection.Id, TenantA, new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "first text"), Ct);
        var oldChunks = document.ChunkIds.Order().ToArray();
        using var stop = new CancellationTokenSource();
        rig.Vectors.AfterUpsert = async () =>
        {
            // What is being written is on the record before it reaches the store, so a killed process leaves no unknown chunks.
            var during = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
            Assert.Equal(3, during.PendingChunkIds!.Count);
            stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await service.UpdateDocumentAsync(
            document.Id, TenantA, new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "second text"), stop.Token));
        rig.Vectors.AfterUpsert = null;

        var stopped = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
        Assert.Equal(RagDocumentStatus.Processing, stopped.Status);
        Assert.Equal("first text", stopped.PreviousVersion!.Content);
        return (rig, service, document, oldChunks);
    }

    [Fact]
    public async Task ARetryAfterAFailedBatch_EmbedsOnlyTheBatchesThatWereNotWritten()
    {
        var rig = new Rig(chunkCount: 5 * 64);
        var collection = await rig.SeedCollectionAsync(TenantA);
        var embeddings = new CapturingEmbeddingGenerator { FailOnCall = 3 };
        rig.Embeddings = embeddings;
        var document = await rig.SeedProcessingAsync(collection);
        var worker = rig.Worker(rig.NewService(), TenantA);

        await worker.RunPassAsync(Ct);
        rig.Clock.Advance(TimeSpan.FromHours(1));
        await worker.RunPassAsync(Ct);

        // Two batches written, the third failed, the retry pays for the third to the fifth only.
        Assert.Equal([64, 64, 64, 64, 64, 64], embeddings.BatchSizes);
        var done = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
        Assert.Equal(RagDocumentStatus.Ready, done.Status);
        Assert.Equal((320, 320), (done.ChunksDone, done.ChunksTotal));
        Assert.Equal(done.ChunkIds.Order(), rig.Vectors.ChunkIdsOf(document.Id).Order());
        Assert.Equal(done.ChunkIds.Order(), rig.Keyword.Ids.Order());
    }

    [Fact]
    public async Task ARetriedIngestionThatEndsFailed_LeavesNoChunks()
    {
        var rig = new Rig(chunkCount: 2 * 64);
        var collection = await rig.SeedCollectionAsync(TenantA);
        rig.Embeddings = new CapturingEmbeddingGenerator { FailOnCall = 2 };
        var document = await rig.SeedProcessingAsync(collection);
        var worker = rig.Worker(rig.NewService(), TenantA);
        await worker.RunPassAsync(Ct);
        rig.Vectors.FailUpserts = true;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            rig.Clock.Advance(TimeSpan.FromHours(1));
            await worker.RunPassAsync(Ct);
        }

        var failed = (await rig.Catalog.GetDocumentAsync(document.Id, TenantA, Ct))!;
        Assert.Equal(RagDocumentStatus.Failed, failed.Status);
        Assert.Empty(rig.Vectors.ChunkIdsOf(document.Id));
    }

    [Fact]
    public async Task AnUpdateOfTheImportanceOnly_EmbedsNothingAndRewritesTheStoredMetadata()
    {
        var rig = new Rig(chunkCount: 3);
        var embeddings = new CapturingEmbeddingGenerator { DescribesItself = true };
        rig.Embeddings = embeddings;
        var collection = await rig.SeedCollectionAsync(TenantA);
        var service = rig.NewService();
        var document = await service.AddDocumentAsync(
            collection.Id, TenantA, new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "same text"), Ct);

        var updated = await service.UpdateDocumentAsync(
            document.Id, TenantA, new SaveRagDocumentCommand("Doc", null, [], 5, "doc.txt", "text/plain", "same text"), Ct);

        Assert.Equal([3], embeddings.BatchSizes);
        Assert.Equal(RagDocumentStatus.Ready, updated!.Status);
        Assert.Equal(updated.ChunkIds.Order(), rig.Vectors.ChunkIdsOf(document.Id).Order());
        Assert.Equal(updated.ChunkIds.Order(), rig.Keyword.Ids.Order());
        Assert.All(updated.ChunkIds, id => Assert.Equal(5, rig.Vectors.ImportanceOf(id)));
    }

    [Fact]
    public async Task AnUpdateThatChangesNothing_KeepsTheSameChunks()
    {
        var rig = new Rig(chunkCount: 3);
        var embeddings = new CapturingEmbeddingGenerator();
        rig.Embeddings = embeddings;
        var collection = await rig.SeedCollectionAsync(TenantA);
        var service = rig.NewService();
        var command = new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "same text");
        var document = await service.AddDocumentAsync(collection.Id, TenantA, command, Ct);

        var updated = await service.UpdateDocumentAsync(document.Id, TenantA, command, Ct);

        Assert.Equal([3], embeddings.BatchSizes);
        Assert.Equal(document.ChunkIds, updated!.ChunkIds);
        Assert.Equal(document.ChunkIds.Order(), rig.Vectors.ChunkIdsOf(document.Id).Order());
        Assert.Equal(document.ChunkIds.Order(), rig.Keyword.Ids.Order());
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Rig
    {
        private readonly int _chunkCount;
        private readonly TimeProvider? _timeProvider;

        public Rig(int chunkCount, TimeProvider? timeProvider = null)
        {
            _chunkCount = chunkCount;
            Clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
            _timeProvider = timeProvider;
            Inner = new InMemoryRagCatalogStore();
            Catalog = new ProbeCatalog(Inner);
            Vectors = new StatefulVectorStore();
            Keyword = new StatefulKeywordBackend();
        }

        public ManualClock Clock { get; }
        public InMemoryRagCatalogStore Inner { get; }
        public ProbeCatalog Catalog { get; }
        public StatefulVectorStore Vectors { get; }
        public StatefulKeywordBackend Keyword { get; }
        public CapturingEmbeddingGenerator? Embeddings { get; set; }

        /// <summary>A new service over the same stores: a "replica", or a process after a restart.</summary>
        public DefaultRagManagementService NewService(
            RagIngestionOptions? options = null,
            IRagCatalogStore? catalog = null,
            IVectorStoreResolver? vectorStoreResolver = null,
            RagIngestionSignal? signal = null)
            => new(
                catalog ?? Catalog,
                Vectors,
                new DefaultRagService(Vectors, Embeddings ?? new CapturingEmbeddingGenerator()),
                new FixedChunker(_chunkCount),
                defaultEmbeddingDimensions: 2,
                graphDocumentStore: new FakeGraphDocumentStore(),
                keywordBackend: Keyword,
                chunkerFactory: new FixedChunkerFactory(new FixedChunker(_chunkCount)),
                vectorStoreResolver: vectorStoreResolver,
                ingestionOptions: options,
                timeProvider: _timeProvider ?? Clock,
                ingestionSignal: signal);

        public RagIngestionWorker Worker(IRagManagementService service, params string[] tenantIds)
            => new(service, TenantsAsync(tenantIds).GetAwaiter().GetResult(), NullLogger<RagIngestionWorker>.Instance);

        public RagIngestionWorker Worker(IRagManagementService service, TenantStatus status, params string[] tenantIds)
        {
            var tenants = TenantsAsync(tenantIds).GetAwaiter().GetResult();
            foreach (var tenant in tenants.ListAsync(cancellationToken: Ct).AsTask().GetAwaiter().GetResult())
            {
                tenants.UpdateAsync(tenant with { Status = status }, Ct).AsTask().GetAwaiter().GetResult();
            }

            return new RagIngestionWorker(service, tenants, NullLogger<RagIngestionWorker>.Instance);
        }

        public async Task<InMemoryTenantStore> TenantsAsync(params string[] ids)
        {
            var store = new InMemoryTenantStore();
            foreach (var id in ids)
            {
                await store.CreateAsync(
                    new Tenant(id, id, TenantStatus.Active, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), Ct);
            }

            return store;
        }

        public async Task<RagCollectionRecord> SeedCollectionAsync(string tenantId)
        {
            var now = DateTimeOffset.UtcNow;
            var collection = new RagCollectionRecord
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                Name = "Docs",
                Description = string.Empty,
                VectorStoreName = $"lari-docs-{tenantId}",
                EmbeddingDimensions = 2,
                IsEnabled = true,
                CreatedAt = now,
                UpdatedAt = now
            };
            await Inner.UpsertCollectionAsync(collection, Ct);
            return collection;
        }

        public async Task<RagDocumentRecord> SeedProcessingAsync(
            RagCollectionRecord collection,
            string? claimedBy = null,
            DateTimeOffset? claimExpiresAt = null)
        {
            var now = Clock.GetUtcNow();
            var document = new RagDocumentRecord(
                Guid.CreateVersion7(), collection.TenantId, collection.Id, "Doc", string.Empty, [], 3, "doc.txt", "text/plain",
                "content", RagDocumentStatus.Processing, [], null, now, now)
            {
                ClaimedBy = claimedBy,
                ClaimExpiresAt = claimExpiresAt
            };
            await Inner.UpsertDocumentAsync(document, Ct);
            return document;
        }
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

    private sealed class FixedChunkerFactory(ITextChunker chunker) : IChunkerFactory
    {
        public ITextChunker Create(ChunkingOptions options, string? tenantId = null) => chunker;
    }

    private sealed class TenantRefusingResolver(IVectorStore store, string refusedTenant) : IVectorStoreResolver
    {
        public ValueTask<IVectorStore> ResolveAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
            => tenantId == refusedTenant
                ? throw new ModuleNotEnabledException("qdrant")
                : ValueTask.FromResult(store);
    }

    private sealed class StatefulVectorStore : IVectorStore
    {
        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<VectorPoint>>(ids
                    .Where(_documentOfChunk.ContainsKey)
                    .Select(id => new VectorPoint(
                        id,
                        _records[id].Metadata ?? new Dictionary<string, object>(),
                        includeVectors ? _records[id].Vector : null))
                    .ToList());
            }
        }

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        private readonly object _gate = new();
        private readonly Dictionary<string, string> _documentOfChunk = [];
        private readonly Dictionary<string, VectorRecord> _records = [];

        public int? ImportanceOf(string chunkId)
        {
            lock (_gate)
            {
                return Convert.ToInt32(_records[chunkId].Metadata![RagMetadataKeys.Importance]);
            }
        }

        /// <summary>Accepts writes without keeping them, like a store that is not persistent.</summary>
        public bool DropWrites { get; set; }

        /// <summary>Forgets every chunk, like a store that restarted without persistence.</summary>
        public void Clear()
        {
            lock (_gate)
            {
                _documentOfChunk.Clear();
            }
        }

        public bool FailUpserts { get; set; }
        public Exception? UpsertFailure { get; set; }
        public TimeSpan UpsertDelay { get; set; }
        public Func<Task>? AfterUpsert { get; set; }
        public List<int> UpsertBatchSizes { get; } = [];

        public IReadOnlyList<string> ChunkIdsOf(Guid documentId)
        {
            lock (_gate)
            {
                return _documentOfChunk.Where(entry => entry.Value == documentId.ToString()).Select(entry => entry.Key).ToList();
            }
        }

        public async Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
        {
            if (UpsertFailure is not null)
            {
                throw UpsertFailure;
            }

            if (FailUpserts)
            {
                throw new InvalidOperationException("Simulated vector store failure.");
            }

            if (UpsertDelay > TimeSpan.Zero)
            {
                await Task.Delay(UpsertDelay, cancellationToken);
            }

            lock (_gate)
            {
                var batch = records.ToList();
                UpsertBatchSizes.Add(batch.Count);
                foreach (var record in batch.Where(_ => !DropWrites))
                {
                    _documentOfChunk[record.Id] = record.Metadata![RagMetadataKeys.DocumentId].ToString()!;
                    _records[record.Id] = record;
                }
            }

            if (AfterUpsert is not null)
            {
                await AfterUpsert();
            }
        }

        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VectorSearchResult>>([]);

        public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _documentOfChunk.Remove(id);
            }

            return Task.CompletedTask;
        }

        public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
        {
            var documentId = filter[RagMetadataKeys.DocumentId].ToString();
            lock (_gate)
            {
                foreach (var key in _documentOfChunk.Where(entry => entry.Value == documentId).Select(entry => entry.Key).ToList())
                {
                    _documentOfChunk.Remove(key);
                }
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

        public IReadOnlyCollection<string> Ids
        {
            get
            {
                lock (_ids)
                {
                    return _ids.ToList();
                }
            }
        }

        public Task IndexAsync(string collectionName, string chunkId, string content, IDictionary<string, object>? metadata = null, CancellationToken cancellationToken = default)
        {
            lock (_ids)
            {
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

    /// <summary>The in-memory catalog with a crash knob and a log of every claim renewal.</summary>
    private sealed class ProbeCatalog(InMemoryRagCatalogStore inner) : IRagCatalogStore
    {
        private readonly object _gate = new();
        private readonly List<int> _renewed = [];

        public bool StopAfterNextDocumentUpsert { get; set; }

        public List<int> RenewedChunksDone
        {
            get
            {
                lock (_gate)
                {
                    return _renewed.ToList();
                }
            }
        }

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
            lock (_gate)
            {
                _renewed.Add(chunksDone);
            }

            return await inner.RenewClaimAsync(id, tenantId, claimedBy, expiresAt, chunksDone, cancellationToken);
        }
    }

    /// <summary>A third-party catalog that implements only the original members: the claim methods keep the throwing defaults.</summary>
    private sealed class NoClaimCatalog(InMemoryRagCatalogStore inner) : IRagCatalogStore
    {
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

        public ValueTask UpsertDocumentAsync(RagDocumentRecord document, CancellationToken cancellationToken = default)
            => inner.UpsertDocumentAsync(document, cancellationToken);

        public ValueTask<bool> DeleteDocumentAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => inner.DeleteDocumentAsync(id, tenantId, cancellationToken);
    }

    /// <summary>Delegates to a real service but fails the recovery pass of one tenant.</summary>
    private sealed class FailingForTenantService(DefaultRagManagementService inner, string failingTenant) : IRagManagementService
    {
        public ValueTask<int> RecoverIngestionAsync(string tenantId, CancellationToken cancellationToken = default)
            => tenantId == failingTenant
                ? throw new InvalidOperationException("Simulated tenant failure.")
                : inner.RecoverIngestionAsync(tenantId, cancellationToken);

        public ValueTask<RagCollectionRecord> CreateCollectionAsync(string tenantId, SaveRagCollectionCommand command, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<RagCollectionRecord?> UpdateCollectionAsync(Guid id, string tenantId, SaveRagCollectionCommand command, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> DeleteCollectionAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<RagDocumentRecord> AddDocumentAsync(Guid collectionId, string tenantId, SaveRagDocumentCommand command, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<RagDocumentRecord> AddDocumentAsync(Guid collectionId, string tenantId, SaveRagDocumentCommand command, ChunkingOptions? chunkingOptions, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<RagDocumentRecord?> UpdateDocumentAsync(Guid id, string tenantId, SaveRagDocumentCommand command, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<RagDocumentRecord?> UpdateDocumentAsync(Guid id, string tenantId, SaveRagDocumentCommand command, ChunkingOptions? chunkingOptions, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> DeleteDocumentAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<int> ReconcileDeletionsAsync(string tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<RagQueryResult>> SearchAsync(Guid collectionId, string tenantId, string query, int limit = 5, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<RagQueryResult>> SearchCollectionAsync(string collectionName, string tenantId, string query, int limit = 5, Lari.AI.Core.Agents.Domain.AgentId? agentId = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<(RagDocumentRecord Document, IReadOnlyList<RagQueryResult> Results)> SearchDocumentAsync(Guid documentId, string tenantId, string query, int limit = 5, Lari.AI.Core.Agents.Domain.AgentId? agentId = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
