using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Vector;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Vector;

/// <summary>A memory whose vector write cannot be made stays saved in the full-text tier and the vector write is queued.</summary>
public sealed class MemoryVectorOutboxTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig
    {
        public required VectorTierHarness Harness { get; init; }

        public required InMemoryFullTextMemoryBackend FullText { get; init; }

        public required InMemoryMemoryAuditStore Audit { get; init; }

        public required CompositeMemoryService Service { get; init; }
    }

    private static async Task<Rig> CreateAsync(
        VectorTierHarness harness,
        IReadOnlyList<MemoryTierKind>? activeTiers = null,
        IMemoryVectorJobStore? jobStore = null,
        IMemoryVectorJobQueue? queue = null)
    {
        var registry = new InMemoryModuleRegistry([new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(VectorTierHarness.Tenant, "qdrant", true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: Ct);
        var fullText = new InMemoryFullTextMemoryBackend();
        var audit = new InMemoryMemoryAuditStore();
        IMemoryConfigResolver? config = null;
        if (activeTiers is not null)
        {
            var mock = new Mock<IMemoryConfigResolver>();
            mock.Setup(resolver => resolver.ResolveAsync(It.IsAny<string>(), It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<MemoryConfig>(new MemoryConfig { ActiveTiers = activeTiers }));
            config = mock.Object;
        }

        var service = new CompositeMemoryService(
            [fullText, harness.Backend],
            auditStore: audit,
            moduleRegistry: registry,
            moduleEnablementStore: enablement,
            configResolver: config,
            vectorJobQueue: queue ?? jobStore ?? harness.Jobs,
            vectorJobStore: jobStore ?? harness.Jobs,
            embeddingProfiles: harness.Resolver);
        return new Rig { Harness = harness, FullText = fullText, Audit = audit, Service = service };
    }

    private static SaveMemoryCommand Command()
        => new("Prefers concise answers.", "session-1", "run-1", "preference", 4, "Useful in future conversations");

    private static Task<UserMemory> SaveAsync(Rig rig, AgentId? agent = null)
        => rig.Service.SaveAsync(VectorTierHarness.Tenant, "user-1", Command(), agent, Ct);

    private static async Task<IReadOnlyList<MemoryVectorJob>> JobsAsync(Rig rig)
        => await rig.Harness.Jobs.ListAsync(VectorTierHarness.Tenant, null, null, null, 50, 0, Ct);

    [Fact]
    public async Task AMemoryWrittenWithoutAGeneratorIsFoundByVectorSearchAfterAReembedding()
    {
        var harness = new VectorTierHarness();
        harness.Generator.Failure = new InvalidOperationException("no embedding generator");
        var rig = await CreateAsync(harness);
        var saved = await SaveAsync(rig);
        harness.Generator.Failure = null;
        var admin = new MemoryEmbeddingReindexAdmin(
            harness.States, harness.Jobs, harness.Policies, harness.Resolver,
            new MemoryEmbeddingChangeGuard(harness.Policies, harness.States, harness.Resolver), harness.Clock);
        var options = new MemoryEmbeddingReindexOptions();
        var reindex = new MemoryEmbeddingReindexService(
            harness.States, harness.Jobs, rig.Audit, harness.Resolver, harness.Backend, options, clock: harness.Clock);
        var worker = new MemoryVectorJobWorker(
            harness.Jobs, harness.Resolver, harness.Backend, [rig.FullText], new MemoryVectorJobOptions(), clock: harness.Clock, audit: rig.Audit);

        var started = await admin.StartAsync(
            VectorTierHarness.Tenant, MemoryReindexMode.Reindex, new MemoryEmbeddingPolicy(Model: "new-model"), true, "admin", true, Ct);
        Assert.True(started.Started, started.Message);
        for (var pass = 0; pass < 6; pass++)
        {
            await reindex.RunOnceAsync(Ct);
            await worker.RunOnceAsync(Ct);
            harness.Clock.Advance(options.LeaseDuration + options.CatchUpDelay);
        }

        Assert.Equal(MemoryReindexState.Completed, (await harness.States.GetAsync(VectorTierHarness.Tenant, Ct))!.Run!.State);
        var found = await harness.Backend.SearchAsync(VectorTierHarness.Tenant, "user-1", "concise", null, 5, Ct);
        Assert.Equal(saved.Id, Assert.Single(found).Id);
        var entry = await rig.Audit.GetWriteEntryAsync(VectorTierHarness.Tenant, saved.Id, Ct);
        Assert.Contains(MemoryTierKind.Vector, entry!.Tiers!);
    }

    [Fact]
    public async Task AProviderFailureKeepsTheMemoryQueuesTheWriteAndTheAuditListsTheTiersWritten()
    {
        var harness = new VectorTierHarness();
        harness.Generator.Failure = new InvalidOperationException("provider says: secret memory text");
        var rig = await CreateAsync(harness);
        var agent = new AgentId(Guid.NewGuid());

        var saved = await SaveAsync(rig, agent);

        Assert.Single(await rig.FullText.SearchAsync(VectorTierHarness.Tenant, "user-1", "concise", null, 5, Ct));
        var job = Assert.Single(await JobsAsync(rig));
        Assert.Equal(MemoryVectorJob.BuildId(VectorTierHarness.Tenant, saved.Id, 0), job.Id);
        Assert.Equal(MemoryVectorJobKind.Write, job.Kind);
        Assert.Equal(MemoryVectorJobState.Pending, job.State);
        Assert.Equal(0, job.Generation);
        Assert.Equal("provider_error", job.Reason);
        Assert.Equal(agent.Value.ToString(), job.AgentId);
        Assert.Equal("session-1", job.SessionId);
        Assert.Equal("run-1", job.RunId);
        Assert.DoesNotContain("secret memory text", job.ToString(), StringComparison.Ordinal);
        var entry = Assert.Single(await rig.Audit.ListAsync(VectorTierHarness.Tenant, "user-1", 10, Ct));
        Assert.Equal([MemoryTierKind.FullText], entry.Tiers);
    }

    [Fact]
    public async Task AUsedUpBudgetQueuesTheWriteInsteadOfLosingTheVector()
    {
        var harness = new VectorTierHarness(budget: new BlockedBudget());
        var rig = await CreateAsync(harness);

        await SaveAsync(rig);

        var job = Assert.Single(await JobsAsync(rig));
        Assert.Equal("budget_blocked", job.Reason);
        Assert.Equal(MemoryVectorJobState.Pending, job.State);
        Assert.Empty(harness.Generator.ModelIds);
    }

    [Fact]
    public async Task AVectorStoreThatIsDownQueuesTheWriteWithTheStoreReason()
    {
        var harness = new VectorTierHarness();
        harness.FlakyStore.Down = true;
        var rig = await CreateAsync(harness);

        await SaveAsync(rig);

        Assert.Equal("store_unavailable", Assert.Single(await JobsAsync(rig)).Reason);
    }

    [Fact]
    public async Task AStoreThatFailsAfterTheEmbeddingIsAlsoAStoreReason()
    {
        var harness = new VectorTierHarness();
        // The collection is created while the store is up; the upsert fails once the store goes down.
        var rig = await CreateAsync(harness);
        await harness.Backend.SaveAsync(VectorTierHarness.Memory("warmup"), Ct);
        harness.FlakyStore.Down = true;

        await SaveAsync(rig);

        Assert.Equal("store_unavailable", Assert.Single(await JobsAsync(rig)).Reason);
    }

    [Fact]
    public async Task ADimensionMismatchIsAConfigurationErrorQueuedAsADeadJobWithoutRetry()
    {
        var harness = new VectorTierHarness(hostDimensions: 5, generatorLength: 3);
        var rig = await CreateAsync(harness);

        var saved = await SaveAsync(rig);

        var job = Assert.Single(await JobsAsync(rig));
        Assert.Equal(saved.Id, job.MemoryId);
        Assert.Equal(MemoryVectorJobState.Dead, job.State);
        Assert.Equal("dimension_mismatch", job.ErrorCode);
    }

    [Fact]
    public async Task ActiveTiersWithoutVectorWriteNoVectorAndQueueNothing()
    {
        var harness = new VectorTierHarness();
        harness.Generator.Failure = new InvalidOperationException("must not be called");
        var rig = await CreateAsync(harness, activeTiers: [MemoryTierKind.FullText]);

        await SaveAsync(rig);

        Assert.Empty(await JobsAsync(rig));
        Assert.Equal(0, await harness.PointsAsync(0));
        var entry = Assert.Single(await rig.Audit.ListAsync(VectorTierHarness.Tenant, "user-1", 10, Ct));
        Assert.Equal([MemoryTierKind.FullText], entry.Tiers);
    }

    [Fact]
    public async Task FullTextIsWrittenEvenWhenThePolicyListsOnlyTheVectorTier()
    {
        var harness = new VectorTierHarness();
        var rig = await CreateAsync(harness, activeTiers: [MemoryTierKind.Vector]);

        await SaveAsync(rig);

        Assert.Single(await rig.FullText.SearchAsync(VectorTierHarness.Tenant, "user-1", "concise", null, 5, Ct));
        Assert.Equal(1, await harness.PointsAsync(0));
        var entry = Assert.Single(await rig.Audit.ListAsync(VectorTierHarness.Tenant, "user-1", 10, Ct));
        Assert.Equal([MemoryTierKind.FullText, MemoryTierKind.Vector], entry.Tiers);
    }

    [Fact]
    public async Task ASuccessfulWriteQueuesNothing()
    {
        var harness = new VectorTierHarness();
        var rig = await CreateAsync(harness);

        await SaveAsync(rig);

        Assert.Empty(await JobsAsync(rig));
        Assert.Equal(1, await harness.PointsAsync(0));
    }

    [Fact]
    public async Task WhileAReindexRunsASaveAlsoQueuesAReindexJobForTheTargetGeneration()
    {
        var harness = new VectorTierHarness();
        var active = new MemoryEmbeddingProfile(null, null, 4, 0);
        var target = new MemoryEmbeddingProfile(null, "model-new", 4, 1);
        await harness.SetStateAsync(active, VectorTierHarness.RunningRun(target, harness.Clock.GetUtcNow()));
        var rig = await CreateAsync(harness);

        var saved = await SaveAsync(rig);

        // No second direct write: the point is in the active generation only and the target generation gets a job.
        Assert.Equal(1, await harness.PointsAsync(0));
        Assert.Equal(0, await harness.PointsAsync(1));
        var job = Assert.Single(await JobsAsync(rig));
        Assert.Equal(MemoryVectorJobKind.Reindex, job.Kind);
        Assert.Equal(1, job.Generation);
        Assert.Equal(MemoryVectorJob.BuildId(VectorTierHarness.Tenant, saved.Id, 1), job.Id);
    }

    [Fact]
    public async Task AFailureToQueueNeverFailsTheSave()
    {
        var harness = new VectorTierHarness();
        harness.Generator.Failure = new InvalidOperationException("down");
        var queue = new Mock<IMemoryVectorJobQueue>();
        queue.Setup(q => q.EnqueueAsync(It.IsAny<MemoryVectorJob>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("queue down"));
        var rig = await CreateAsync(harness, queue: queue.Object);

        var saved = await SaveAsync(rig);

        Assert.NotNull(saved);
        Assert.Single(await rig.FullText.SearchAsync(VectorTierHarness.Tenant, "user-1", "concise", null, 5, Ct));
    }

    [Fact]
    public async Task ErasingAMemoryRemovesItsQueuedJobs()
    {
        var harness = new VectorTierHarness();
        harness.Generator.Failure = new InvalidOperationException("down");
        var rig = await CreateAsync(harness);
        var saved = await SaveAsync(rig);
        Assert.Single(await JobsAsync(rig));
        harness.Generator.Failure = null;

        await rig.Service.DeleteAsync(VectorTierHarness.Tenant, "user-1", saved.Id, Ct);

        Assert.Empty(await JobsAsync(rig));
    }

    [Fact]
    public async Task ErasingAUserRemovesTheirQueuedJobsAndPoints()
    {
        var harness = new VectorTierHarness();
        var rig = await CreateAsync(harness);
        await SaveAsync(rig);
        harness.Generator.Failure = new InvalidOperationException("down");
        await rig.Service.SaveAsync(
            VectorTierHarness.Tenant, "user-1", new SaveMemoryCommand("Likes tea.", "session-1", "run-1", "preference", 3, "stated"), null, Ct);
        Assert.Single(await JobsAsync(rig));
        harness.Generator.Failure = null;

        var deleted = await rig.Service.DeleteAllForUserAsync(VectorTierHarness.Tenant, "user-1", Ct);

        Assert.Equal(2, deleted);
        Assert.Empty(await JobsAsync(rig));
        Assert.Equal(0, await harness.PointsAsync(0));
    }

    [Fact]
    public async Task AFailureToDeleteTheJobsSurfacesAsATierFailure()
    {
        var harness = new VectorTierHarness();
        var store = new Mock<IMemoryVectorJobStore>();
        store.Setup(s => s.DeleteForMemoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("job store down"));
        var rig = await CreateAsync(harness, jobStore: store.Object);
        var saved = await SaveAsync(rig);

        var error = await Assert.ThrowsAsync<MemoryEraseIncompleteException>(
            () => rig.Service.DeleteAsync(VectorTierHarness.Tenant, "user-1", saved.Id, Ct));
        Assert.Contains("vector-jobs", error.FailedTiers);
    }
}
