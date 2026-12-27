using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Vector;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Vector;

public sealed class MemoryEmbeddingReindexServiceTests
{
    private const string Tenant = VectorTierHarness.Tenant;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class RecordingWriter : IMemoryVectorWriter
    {
        public List<(string UserId, int Generation)> GenerationsDeleted { get; } = [];

        public List<int> TenantGenerationsDeleted { get; } = [];

        public Task DeleteTenantGenerationAsync(string tenantId, int generation, CancellationToken cancellationToken = default)
        {
            TenantGenerationsDeleted.Add(generation);
            return Task.CompletedTask;
        }

        /// <summary>How many of the next generation drops fail (the vector store is down).</summary>
        public int FailuresLeft { get; set; }

        public Task SaveToGenerationAsync(UserMemory memory, MemoryEmbeddingProfile profile, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task DeleteGenerationAsync(string tenantId, string userId, int generation, CancellationToken cancellationToken = default)
        {
            if (FailuresLeft > 0)
            {
                FailuresLeft--;
                throw new InvalidOperationException("vector store is down");
            }

            GenerationsDeleted.Add((userId, generation));
            return Task.CompletedTask;
        }
    }

    /// <summary>An audit store that fails the n-th keyset query (a restart in the middle of the enumeration).</summary>
    private sealed class FlakyAuditStore(IMemoryAuditStore inner) : IMemoryAuditStore
    {
        public int Queries { get; private set; }

        public int FailOnQuery { get; set; } = int.MaxValue;

        public ValueTask RecordAsync(MemoryAuditEntry entry, CancellationToken cancellationToken = default) => inner.RecordAsync(entry, cancellationToken);

        public ValueTask<IReadOnlyList<MemoryAuditEntry>> ListAsync(string tenantId, string? userId, int limit, CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, userId, limit, cancellationToken);

        public ValueTask<IReadOnlyList<MemoryAuditEntry>> ListExpiredWritesAsync(string tenantId, DateTimeOffset olderThan, CancellationToken cancellationToken = default)
            => inner.ListExpiredWritesAsync(tenantId, olderThan, cancellationToken);

        public ValueTask<MemoryAuditEntry?> GetWriteEntryAsync(string tenantId, string memoryId, CancellationToken cancellationToken = default)
            => inner.GetWriteEntryAsync(tenantId, memoryId, cancellationToken);

        public Func<int, Task>? OnQuery { get; set; }

        public async ValueTask<MemoryMapPage> QueryLiveWritesAsync(string tenantId, MemoryMapQuery query, CancellationToken cancellationToken = default)
        {
            Queries++;
            var number = Queries;
            if (OnQuery is not null)
            {
                await OnQuery(number);
            }

            if (number >= FailOnQuery)
            {
                throw new InvalidOperationException("audit store down");
            }

            return await inner.QueryLiveWritesAsync(tenantId, query, cancellationToken);
        }

        public ValueTask<MemoryMapGroupResult> CountLiveWritesAsync(string tenantId, MemoryMapQuery query, MemoryMapGroupBy by, CancellationToken cancellationToken = default)
            => inner.CountLiveWritesAsync(tenantId, query, by, cancellationToken);

        public ValueTask<int> RedactSearchDetailsAsync(string tenantId, string? userId, DateTimeOffset? olderThan, DateTimeOffset redactedAt, CancellationToken cancellationToken = default)
            => inner.RedactSearchDetailsAsync(tenantId, userId, olderThan, redactedAt, cancellationToken);

        public ValueTask MarkDeletedAsync(string tenantId, string memoryId, DateTimeOffset deletedAt, CancellationToken cancellationToken = default)
            => inner.MarkDeletedAsync(tenantId, memoryId, deletedAt, cancellationToken);
    }

    private sealed class Rig
    {
        public VectorTierHarness Harness { get; } = new(hostDimensions: 4);

        public InMemoryMemoryAuditStore InnerAudit { get; } = new();

        public FlakyAuditStore Audit { get; }

        public RecordingWriter Writer { get; } = new();

        public MemoryEmbeddingReindexOptions Options { get; } = new()
        {
            PageSize = 2,
            MaxEnqueuePerSecond = 0,
            CatchUpDelay = TimeSpan.Zero,
            OldGenerationGrace = TimeSpan.Zero,
            LeaseDuration = TimeSpan.FromMinutes(2),
            DrainCheckInterval = TimeSpan.FromSeconds(10)
        };

        public MemoryEmbeddingReindexService Service { get; }

        public MemoryEmbeddingReindexAdmin Admin { get; }

        public Rig()
        {
            Audit = new FlakyAuditStore(InnerAudit);
            Service = NewService();
            Admin = new MemoryEmbeddingReindexAdmin(
                Harness.States, Harness.Jobs, Harness.Policies, Harness.Resolver,
                new MemoryEmbeddingChangeGuard(Harness.Policies, Harness.States, Harness.Resolver), Harness.Clock);
        }

        public MemoryEmbeddingReindexService NewService()
            => new(Harness.States, Harness.Jobs, Audit, Harness.Resolver, Writer, Options, clock: Harness.Clock);

        /// <summary>Seeds <paramref name="count"/> live memories of two users, one second apart, the newest last.</summary>
        public async Task SeedAsync(int count, Func<int, IReadOnlyList<MemoryTierKind>?>? tiers = null, DateTimeOffset? start = null)
        {
            var first = start ?? Harness.Clock.GetUtcNow().AddMinutes(-10);
            for (var index = 0; index < count; index++)
            {
                await AddEntryAsync($"memory-{index}", $"user-{index % 2}", first.AddSeconds(index), tiers?.Invoke(index));
            }
        }

        public ValueTask AddEntryAsync(string memoryId, string userId, DateTimeOffset at, IReadOnlyList<MemoryTierKind>? tiers = null)
            => InnerAudit.RecordAsync(
                new MemoryAuditEntry(Guid.NewGuid(), Tenant, userId, MemoryAuditAction.Write, "excerpt", at)
                {
                    MemoryId = memoryId,
                    Tiers = tiers,
                    AgentId = new AgentId(Guid.Parse("11111111-1111-1111-1111-111111111111")),
                    SessionId = "session-1",
                    RunId = "run-1"
                },
                Ct);

        public async Task ActivateAsync(int dimensions = 4)
            => await Harness.SetStateAsync(new MemoryEmbeddingProfile(null, null, dimensions, 0));

        public async Task<MemoryReindexRun> StartReindexAsync(MemoryEmbeddingPolicy? to = null)
        {
            var result = await Admin.StartAsync(Tenant, MemoryReindexMode.Reindex, to ?? new MemoryEmbeddingPolicy(Dimensions: 8), true, "admin-1", true, Ct);
            Assert.True(result.Started, result.Message);
            return result.Run!;
        }

        /// <summary>Moves the clock past the lease of the run and makes one pass.</summary>
        public async Task<int> PassAsync(TimeSpan? advance = null)
        {
            Harness.Clock.Advance(advance ?? Options.LeaseDuration + TimeSpan.FromSeconds(1));
            return await Service.RunOnceAsync(Ct);
        }

        public async Task<MemoryReindexRun> RunAsync() => (await Harness.States.GetAsync(Tenant, Ct))!.Run!;

        public async Task<IReadOnlyList<MemoryVectorJob>> JobsAsync(int generation)
            => await Harness.Jobs.ListAsync(Tenant, null, null, generation, 1000, 0, Ct);

        public async Task SettleAllAsync(int generation, MemoryVectorJobState state = MemoryVectorJobState.Done)
        {
            foreach (var job in await JobsAsync(generation))
            {
                await Harness.Jobs.UpdateAsync(job with { State = state, ErrorCode = state == MemoryVectorJobState.Dead ? "provider_error" : null }, Ct);
            }
        }
    }

    // ---- enumeration -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task APendingRun_IsClaimed_AndEveryLiveMemoryGetsOneReindexJobInTheTargetGeneration()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        await rig.SeedAsync(5);
        var started = await rig.StartReindexAsync();
        Assert.Equal(MemoryReindexState.Pending, started.State);

        Assert.Equal(1, await rig.Service.RunOnceAsync(Ct));

        var run = await rig.RunAsync();
        Assert.Equal(MemoryReindexState.Running, run.State);
        Assert.True(run.EnumerationDone);
        Assert.Equal(5, run.Enqueued);
        Assert.NotNull(run.EnumerationStartedAt);
        var jobs = await rig.JobsAsync(1);
        Assert.Equal(5, jobs.Count);
        Assert.All(jobs, job =>
        {
            Assert.Equal(MemoryVectorJobKind.Reindex, job.Kind);
            Assert.Equal("reindex", job.Reason);
            Assert.Equal(MemoryVectorJobState.Pending, job.State);
            Assert.Equal("11111111-1111-1111-1111-111111111111", job.AgentId);
            Assert.Equal("session-1", job.SessionId);
        });
        Assert.Equal(["user-0", "user-1"], jobs.Select(job => job.UserId).Distinct().Order().ToArray());
        // The active profile is untouched until the switch.
        Assert.Equal(0, (await rig.Harness.States.GetAsync(Tenant, Ct))!.Active!.Generation);
    }

    [Fact]
    public async Task TheEnumeration_ResumesFromTheSavedCursor_AfterAFailure()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        await rig.SeedAsync(5);
        await rig.StartReindexAsync();
        rig.Audit.FailOnQuery = 2;

        // The service logs the failure and the run keeps what the first page saved.
        await rig.Service.RunOnceAsync(Ct);
        var afterFailure = await rig.RunAsync();
        Assert.False(afterFailure.EnumerationDone);
        Assert.Equal(2, afterFailure.Enqueued);
        Assert.NotNull(afterFailure.Cursor);
        Assert.Equal(2, (await rig.JobsAsync(1)).Count);

        rig.Audit.FailOnQuery = int.MaxValue;
        var before = rig.Audit.Queries;
        await rig.PassAsync();

        var run = await rig.RunAsync();
        Assert.True(run.EnumerationDone);
        Assert.Equal(5, run.Enqueued);
        Assert.Equal(5, (await rig.JobsAsync(1)).Count);
        // Two more pages (2 + 1 memories), not three: the first page was not read again.
        Assert.Equal(2, rig.Audit.Queries - before);
    }

    [Fact]
    public async Task TheEnqueue_IsIdempotent_AJobThatIsDoneIsNotQueuedAgain()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        await rig.SeedAsync(3);
        await rig.StartReindexAsync();
        await rig.Service.RunOnceAsync(Ct);
        await rig.SettleAllAsync(1);

        // A second pass over the same memories (the catch-up, or a resumed page) leaves the finished jobs as they are.
        await rig.Service.RunOnceAsync(Ct);
        await rig.PassAsync();

        Assert.All(await rig.JobsAsync(1), job => Assert.Equal(MemoryVectorJobState.Done, job.State));
        Assert.Equal(3, (await rig.JobsAsync(1)).Count);
    }

    // ---- cancel --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ACancelRequest_DropsTheTargetJobsAndCollections_AndKeepsTheActiveProfile()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        await rig.SeedAsync(4);
        await rig.StartReindexAsync();
        await rig.Service.RunOnceAsync(Ct);
        Assert.Equal(4, (await rig.JobsAsync(1)).Count);

        var cancelled = await rig.Admin.CancelAsync(Tenant, Ct);
        Assert.True(cancelled!.CancelRequested);
        await rig.PassAsync();

        var state = (await rig.Harness.States.GetAsync(Tenant, Ct))!;
        Assert.Equal(MemoryReindexState.Cancelled, state.Run!.State);
        Assert.NotNull(state.Run.CompletedAt);
        Assert.Null(state.Run.LeaseUntil);
        Assert.Equal(0, state.Active!.Generation);
        Assert.Empty(await rig.JobsAsync(1));
        Assert.Equal(new[] { ("user-0", 1), ("user-1", 1) }, rig.Writer.GenerationsDeleted.OrderBy(item => item.UserId).ToArray());
        Assert.Equal([1], rig.Writer.TenantGenerationsDeleted);
    }

    [Fact]
    public async Task ACancelBeforeTheFirstPage_StopsWithoutQueueingAnything()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        await rig.SeedAsync(4);
        await rig.StartReindexAsync();
        await rig.Admin.CancelAsync(Tenant, Ct);

        await rig.Service.RunOnceAsync(Ct);

        Assert.Equal(MemoryReindexState.Cancelled, (await rig.RunAsync()).State);
        Assert.Equal(0, rig.Audit.Queries);
        Assert.Empty(await rig.JobsAsync(1));
    }

    [Fact]
    public async Task ACancelRequestedWhileEnumerating_IsSeenBeforeTheNextPage()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        await rig.SeedAsync(6);
        await rig.StartReindexAsync();
        rig.Audit.FailOnQuery = 2;
        await rig.Service.RunOnceAsync(Ct);
        rig.Audit.FailOnQuery = int.MaxValue;
        await rig.Admin.CancelAsync(Tenant, Ct);

        await rig.PassAsync();

        Assert.Equal(MemoryReindexState.Cancelled, (await rig.RunAsync()).State);
        Assert.Empty(await rig.JobsAsync(1));
    }

    [Fact]
    public async Task ACancelledBackfill_StopsButKeepsTheQueuedJobsOfTheActiveGeneration()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        await rig.SeedAsync(3, _ => [MemoryTierKind.FullText]);
        var result = await rig.Admin.StartAsync(Tenant, MemoryReindexMode.Backfill, null, false, "admin-1", true, Ct);
        Assert.True(result.Started);
        await rig.Service.RunOnceAsync(Ct);
        await rig.Admin.CancelAsync(Tenant, Ct);

        await rig.PassAsync();

        Assert.Equal(MemoryReindexState.Cancelled, (await rig.RunAsync()).State);
        Assert.Equal(3, (await rig.JobsAsync(0)).Count);
        Assert.Empty(rig.Writer.GenerationsDeleted);
    }

    // ---- completion and the switch ---------------------------------------------------------------------------------------

    [Fact]
    public async Task TheRun_WaitsForOpenJobs_ThenMakesTheCatchUpPass_ThenSwitchesAndDropsTheOldGeneration()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        await rig.SeedAsync(4);
        var started = await rig.StartReindexAsync();
        await rig.Service.RunOnceAsync(Ct);

        // Jobs are still pending: the run only waits.
        await rig.PassAsync();
        Assert.Equal(MemoryReindexState.Running, (await rig.RunAsync()).State);
        Assert.False((await rig.RunAsync()).CatchUpDone);

        // All jobs done: the catch-up pass runs first, the switch comes on the next pass.
        await rig.SettleAllAsync(1);
        await rig.PassAsync();
        Assert.True((await rig.RunAsync()).CatchUpDone);
        Assert.Equal(0, (await rig.Harness.States.GetAsync(Tenant, Ct))!.Active!.Generation);

        await rig.PassAsync();

        var state = (await rig.Harness.States.GetAsync(Tenant, Ct))!;
        Assert.Equal(MemoryReindexState.Completed, state.Run!.State);
        Assert.Equal(1, state.Active!.Generation);
        Assert.Equal(8, state.Active.Dimensions);
        Assert.Equal(started.Target, state.Active);
        Assert.Null(state.Run.LeaseUntil);
        Assert.Equal(new[] { ("user-0", 0), ("user-1", 0) }, rig.Writer.GenerationsDeleted.OrderBy(item => item.UserId).ToArray());
        // The tenant now resolves to the new generation.
        Assert.Equal(1, (await rig.Harness.Resolver.ResolveAsync(Tenant, forWrite: false, Ct)).Profile.Generation);
    }

    [Fact]
    public async Task TheCatchUpPass_QueuesAMemorySavedAfterTheEnumerationStarted_AndTheSwitchWaitsForItsJob()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        await rig.SeedAsync(3);
        await rig.StartReindexAsync();
        await rig.Service.RunOnceAsync(Ct);
        await rig.SettleAllAsync(1);
        // Saved on an instance that had not yet learned about the run: it queued no job for the target generation.
        await rig.AddEntryAsync("late-memory", "user-0", rig.Harness.Clock.GetUtcNow().AddSeconds(5));

        await rig.PassAsync();
        var late = (await rig.JobsAsync(1)).Single(job => job.MemoryId == "late-memory");
        Assert.Equal(MemoryVectorJobState.Pending, late.State);

        await rig.PassAsync();
        Assert.Equal(MemoryReindexState.Running, (await rig.RunAsync()).State);

        await rig.SettleAllAsync(1);
        await rig.PassAsync();
        Assert.Equal(MemoryReindexState.Completed, (await rig.RunAsync()).State);
        Assert.Equal(1, (await rig.Harness.States.GetAsync(Tenant, Ct))!.Active!.Generation);
    }

    [Fact]
    public async Task TheCatchUpPass_WaitsForTheCacheLifetimeToPass()
    {
        var rig = new Rig();
        rig.Options.CatchUpDelay = TimeSpan.FromSeconds(45);
        await rig.ActivateAsync();
        await rig.SeedAsync(2);
        await rig.StartReindexAsync();
        await rig.Service.RunOnceAsync(Ct);
        await rig.SettleAllAsync(1);

        await rig.PassAsync(TimeSpan.FromSeconds(11));
        Assert.False((await rig.RunAsync()).CatchUpDone);

        await rig.PassAsync(TimeSpan.FromSeconds(40));
        Assert.True((await rig.RunAsync()).CatchUpDone);
    }

    [Fact]
    public async Task ADeadJob_FailsTheRunOnlyOnceNothingElseIsOpen_AndRequeueingResumesIt()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        await rig.SeedAsync(3);
        await rig.StartReindexAsync();
        await rig.Service.RunOnceAsync(Ct);
        var jobs = await rig.JobsAsync(1);
        await rig.Harness.Jobs.UpdateAsync(jobs[0] with { State = MemoryVectorJobState.Dead, ErrorCode = "dimension_mismatch" }, Ct);

        // Two jobs are still pending: the run is not failed yet (a job of a run that is not Running would be skipped).
        await rig.PassAsync();
        Assert.Equal(MemoryReindexState.Running, (await rig.RunAsync()).State);

        foreach (var job in (await rig.JobsAsync(1)).Where(job => job.State == MemoryVectorJobState.Pending))
        {
            await rig.Harness.Jobs.UpdateAsync(job with { State = MemoryVectorJobState.Done }, Ct);
        }

        await rig.PassAsync();
        var failed = await rig.RunAsync();
        Assert.Equal(MemoryReindexState.Failed, failed.State);
        Assert.Equal("jobs_dead", failed.ErrorCode);
        Assert.Null(failed.LeaseUntil);
        Assert.Equal(0, (await rig.Harness.States.GetAsync(Tenant, Ct))!.Active!.Generation);

        var (queued, resumed) = await rig.Admin.RequeueAsync(Tenant, null, 1000, Ct);
        Assert.Equal(1, queued);
        Assert.True(resumed);
        Assert.Equal(MemoryReindexState.Running, (await rig.RunAsync()).State);

        await rig.SettleAllAsync(1);
        await rig.PassAsync();
        await rig.PassAsync();
        await rig.PassAsync();
        Assert.Equal(MemoryReindexState.Completed, (await rig.RunAsync()).State);
    }

    // ---- backfill --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ABackfill_QueuesOnlyTheMemoriesThatWereNotWrittenToTheVectorTier_IntoTheActiveGeneration_AndCompletesWithoutASwitch()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        IReadOnlyList<MemoryTierKind>?[] tiers =
        [
            [MemoryTierKind.FullText],                       // written before the vector tier was on
            [MemoryTierKind.FullText, MemoryTierKind.Vector], // already in the vector tier
            null,                                            // an old entry without the list: cannot tell, so it is queued
            [MemoryTierKind.FullText, MemoryTierKind.Graph]
        ];
        await rig.SeedAsync(4, index => tiers[index]);
        var result = await rig.Admin.StartAsync(Tenant, MemoryReindexMode.Backfill, null, false, "admin-1", true, Ct);
        Assert.True(result.Started);
        Assert.Equal(0, result.Run!.Target.Generation);

        await rig.Service.RunOnceAsync(Ct);

        var jobs = await rig.JobsAsync(0);
        Assert.Equal(["memory-0", "memory-2", "memory-3"], jobs.Select(job => job.MemoryId).Order().ToArray());
        Assert.All(jobs, job =>
        {
            Assert.Equal(MemoryVectorJobKind.Backfill, job.Kind);
            Assert.Equal("backfill", job.Reason);
        });

        await rig.SettleAllAsync(0);
        await rig.PassAsync();

        var state = (await rig.Harness.States.GetAsync(Tenant, Ct))!;
        Assert.Equal(MemoryReindexState.Completed, state.Run!.State);
        Assert.False(state.Run.CatchUpDone);
        Assert.Equal(0, state.Active!.Generation);
        Assert.Empty(rig.Writer.GenerationsDeleted);
    }

    // ---- the lease -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TwoServices_NeverProcessTheSameRunAtTheSameTime_AndTheOtherTakesOverWhenTheLeaseExpires()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        await rig.SeedAsync(5);
        await rig.StartReindexAsync();
        var second = rig.NewService();

        // The first service enumerates the run and waits for its jobs, holding a short lease.
        Assert.Equal(1, await rig.Service.RunOnceAsync(Ct));
        Assert.Equal(0, await second.RunOnceAsync(Ct));
        Assert.Equal(5, (await rig.JobsAsync(1)).Count);

        // The lease runs out (the first instance is gone): the other one claims the run and carries on.
        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(3));
        await rig.SettleAllAsync(1);
        Assert.Equal(1, await second.RunOnceAsync(Ct));
        Assert.Equal(0, await rig.Service.RunOnceAsync(Ct));
        Assert.True((await rig.RunAsync()).CatchUpDone);
    }

    [Fact]
    public async Task AServiceThatLostItsLease_StopsWithoutOverwritingTheNewOwner()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        await rig.SeedAsync(5);
        await rig.StartReindexAsync();
        // The first page is read, then the instance stalls; before it continues another instance takes the run over.
        var stolen = false;
        var second = rig.NewService();
        rig.Audit.OnQuery = async query =>
        {
            if (!stolen && query == 2)
            {
                stolen = true;
                rig.Harness.Clock.Advance(TimeSpan.FromMinutes(3));
                await second.RunOnceAsync(Ct);
            }
        };

        await rig.Service.RunOnceAsync(Ct);

        var run = await rig.RunAsync();
        Assert.True(run.EnumerationDone);
        Assert.Equal(5, (await rig.JobsAsync(1)).Count);
        Assert.Equal(MemoryReindexState.Running, run.State);
    }

    [Fact]
    public async Task AFinishedRun_IsNotClaimedAgain()
    {
        var rig = new Rig();
        await rig.ActivateAsync();
        await rig.SeedAsync(1);
        await rig.StartReindexAsync();
        await rig.Service.RunOnceAsync(Ct);
        await rig.SettleAllAsync(1);
        await rig.PassAsync();
        await rig.PassAsync();
        Assert.Equal(MemoryReindexState.Completed, (await rig.RunAsync()).State);

        Assert.Equal(0, await rig.PassAsync());
    }

    /// <summary>Settles the jobs, makes the catch-up pass and the switch; returns after the run is Completed.</summary>
    private static async Task SwitchAsync(Rig rig)
    {
        await rig.StartReindexAsync();
        await rig.Service.RunOnceAsync(Ct);
        await rig.SettleAllAsync(1);
        await rig.PassAsync();
        await rig.PassAsync();
        Assert.Equal(MemoryReindexState.Completed, (await rig.RunAsync()).State);
    }

    [Fact]
    public async Task TheOldGeneration_IsWrittenIntoTheStateBySwitch_AndDroppedByALaterPass_EvenByAnotherInstance()
    {
        var rig = new Rig();
        rig.Options.OldGenerationGrace = TimeSpan.FromSeconds(45);
        await rig.ActivateAsync();
        await rig.SeedAsync(4);

        await SwitchAsync(rig);

        // Nothing waits in memory: the generation to drop is durable, due after the grace.
        var state = (await rig.Harness.States.GetAsync(Tenant, Ct))!;
        var purge = Assert.Single(state.PendingPurges!);
        Assert.Equal(0, purge.Generation);
        Assert.Empty(rig.Writer.GenerationsDeleted);

        // A restart: another service instance finds the entry and drops the collections once the grace has passed.
        var restarted = rig.NewService();
        rig.Harness.Clock.Advance(TimeSpan.FromSeconds(46));
        await restarted.RunOnceAsync(Ct);

        Assert.Equal(new[] { ("user-0", 0), ("user-1", 0) }, rig.Writer.GenerationsDeleted.OrderBy(item => item.UserId).ToArray());
        Assert.Null((await rig.Harness.States.GetAsync(Tenant, Ct))!.PendingPurges);
    }

    [Fact]
    public async Task AFailedDropOfTheOldGeneration_StaysInTheState_AndIsRetried()
    {
        var rig = new Rig();
        rig.Options.PurgeRetryInterval = TimeSpan.FromMinutes(5);
        await rig.ActivateAsync();
        await rig.SeedAsync(4);
        rig.Writer.FailuresLeft = 100;

        await SwitchAsync(rig);

        // The drop failed in the pass of the switch: the run is Completed and the generation is still listed.
        Assert.Equal(0, Assert.Single((await rig.Harness.States.GetAsync(Tenant, Ct))!.PendingPurges!).Generation);
        Assert.Empty(rig.Writer.GenerationsDeleted);

        // Not due again before the retry interval ...
        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Writer.FailuresLeft = 0;
        await rig.Service.RunOnceAsync(Ct);
        Assert.Empty(rig.Writer.GenerationsDeleted);

        // ... and dropped once it is, after which the entry is gone.
        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(5));
        await rig.Service.RunOnceAsync(Ct);
        Assert.Equal(new[] { ("user-0", 0), ("user-1", 0) }, rig.Writer.GenerationsDeleted.OrderBy(item => item.UserId).ToArray());
        Assert.Null((await rig.Harness.States.GetAsync(Tenant, Ct))!.PendingPurges);
    }

    [Fact]
    public async Task ACancelledRun_DropsItsTargetAgain_AfterTheGrace_ForAWorkerThatWasStillWriting()
    {
        var rig = new Rig();
        rig.Options.OldGenerationGrace = TimeSpan.FromSeconds(45);
        await rig.ActivateAsync();
        await rig.SeedAsync(4);
        await rig.StartReindexAsync();
        await rig.Service.RunOnceAsync(Ct);
        await rig.Admin.CancelAsync(Tenant, Ct);

        await rig.PassAsync();

        var state = (await rig.Harness.States.GetAsync(Tenant, Ct))!;
        Assert.Equal(MemoryReindexState.Cancelled, state.Run!.State);
        Assert.Equal(1, Assert.Single(state.PendingPurges!).Generation);
        Assert.Empty(rig.Writer.GenerationsDeleted);

        rig.Harness.Clock.Advance(TimeSpan.FromSeconds(46));
        await rig.Service.RunOnceAsync(Ct);

        Assert.Equal(new[] { ("user-0", 1), ("user-1", 1) }, rig.Writer.GenerationsDeleted.OrderBy(item => item.UserId).ToArray());
        Assert.Equal([1], rig.Writer.TenantGenerationsDeleted);
        Assert.Null((await rig.Harness.States.GetAsync(Tenant, Ct))!.PendingPurges);
    }

    [Fact]
    public void TheCursor_RoundTrips_AndAGarbledOneRestartsTheEnumeration()
    {
        var cursor = new MemoryMapCursor(new DateTimeOffset(2026, 3, 1, 10, 0, 0, 123, TimeSpan.Zero), "memory|with|bars");

        var parsed = MemoryEmbeddingReindexService.ParseCursor(MemoryEmbeddingReindexService.EncodeCursor(cursor));

        Assert.Equal(cursor, parsed);
        Assert.Null(MemoryEmbeddingReindexService.ParseCursor("garbage"));
        Assert.Null(MemoryEmbeddingReindexService.ParseCursor("-5|x"));
        Assert.Null(MemoryEmbeddingReindexService.ParseCursor(null));
    }

    [Fact]
    public void TheOptions_AreValidated_WithTheKeyNamed()
    {
        var bad = new MemoryEmbeddingReindexOptions { PageSize = 0 };
        var error = Assert.Throws<InvalidOperationException>(bad.Validate);
        Assert.Contains("Memory:EmbeddingReindex", error.Message);
        Assert.Throws<InvalidOperationException>(new MemoryEmbeddingReindexOptions { PollInterval = TimeSpan.Zero }.Validate);
        new MemoryEmbeddingReindexOptions().Validate();
    }
}
