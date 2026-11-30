using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Runtime.Memory.Vector;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Vector;

public sealed class MemoryEmbeddingReindexAdminTests
{
    private const string Tenant = VectorTierHarness.Tenant;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FailingPolicyStore(IMemoryPolicyStore inner) : IMemoryPolicyStore
    {
        public bool FailUpserts { get; set; }

        public ValueTask<MemoryGovernancePolicy> GetAsync(string tenantId, CancellationToken cancellationToken = default)
            => inner.GetAsync(tenantId, cancellationToken);

        public ValueTask<MemoryGovernancePolicy> GetAsync(string tenantId, AgentId? agentId, CancellationToken cancellationToken = default)
            => inner.GetAsync(tenantId, agentId, cancellationToken);

        public ValueTask UpsertAsync(MemoryGovernancePolicy policy, CancellationToken cancellationToken = default)
            => FailUpserts ? throw new InvalidOperationException("policy store down") : inner.UpsertAsync(policy, cancellationToken);

        public ValueTask<IReadOnlyList<MemoryGovernancePolicy>> ListWithRetentionAsync(CancellationToken cancellationToken = default)
            => inner.ListWithRetentionAsync(cancellationToken);
    }

    private static (VectorTierHarness Harness, FailingPolicyStore Policies, MemoryEmbeddingReindexAdmin Admin) Rig()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        var policies = new FailingPolicyStore(harness.Policies);
        var admin = new MemoryEmbeddingReindexAdmin(
            harness.States, harness.Jobs, policies, harness.Resolver,
            new MemoryEmbeddingChangeGuard(policies, harness.States, harness.Resolver), harness.Clock);
        return (harness, policies, admin);
    }

    private static MemoryEmbeddingProfile Active(int generation = 0, int dimensions = 4) => new(null, null, dimensions, generation);

    [Fact]
    public async Task StartingAReindex_WithAnEmbedding_RecordsThePendingRunWithTheNextGeneration_AndSavesThePolicy()
    {
        var (harness, _, admin) = Rig();
        await harness.SetStateAsync(Active());

        var result = await admin.StartAsync(Tenant, MemoryReindexMode.Reindex, new MemoryEmbeddingPolicy("openai", "m", 8), true, "admin-1", true, Ct);

        Assert.Equal(MemoryReindexStartOutcome.Started, result.Outcome);
        var run = (await harness.States.GetAsync(Tenant, Ct))!.Run!;
        Assert.Equal(result.Run!.Id, run.Id);
        Assert.Equal(MemoryReindexState.Pending, run.State);
        Assert.Equal(MemoryReindexMode.Reindex, run.Mode);
        Assert.Equal(new MemoryEmbeddingProfile("openai", "m", 8, 1), run.Target);
        Assert.Equal("admin-1", run.StartedBy);
        Assert.Equal(new MemoryEmbeddingPolicy("openai", "m", 8), (await harness.Policies.GetAsync(Tenant, Ct)).Embedding);
        // The tenant keeps its recorded profile until the switch.
        Assert.Equal(0, (await harness.States.GetAsync(Tenant, Ct))!.Active!.Generation);
    }

    [Fact]
    public async Task StartingOverAFailedReindex_AbandonsIt_ItsGenerationIsPurgedAndItsJobsAreRemoved()
    {
        var (harness, _, admin) = Rig();
        var now = harness.Clock.GetUtcNow();
        var failedRun = new MemoryReindexRun("run-failed", MemoryReindexMode.Reindex, new MemoryEmbeddingProfile(null, null, 8, 1), MemoryReindexState.Failed, now, now, "admin")
        {
            ErrorCode = "jobs_dead"
        };
        await harness.States.UpsertAsync(new MemoryEmbeddingState(Tenant, Active(), failedRun, now), Ct);
        await harness.Jobs.EnqueueAsync(
            new MemoryVectorJob(MemoryVectorJob.BuildId(Tenant, "m1", 1), Tenant, "user-1", "m1", 1, MemoryVectorJobKind.Reindex, MemoryVectorJobState.Dead, 5, now, now, now), Ct);

        var result = await admin.StartAsync(Tenant, MemoryReindexMode.Reindex, new MemoryEmbeddingPolicy(Dimensions: 16), true, "admin-1", true, Ct);

        Assert.True(result.Started);
        Assert.Equal(2, result.Run!.Target.Generation);
        var state = (await harness.States.GetAsync(Tenant, Ct))!;
        Assert.Equal(1, Assert.Single(state.PendingPurges!).Generation);
        Assert.Empty(await harness.Jobs.ListAsync(Tenant, null, null, 1, 100, 0, Ct));
    }

    [Fact]
    public async Task StartingAReindex_WithoutAnEmbedding_UsesTheSavedPolicy()
    {
        var (harness, _, admin) = Rig();
        await harness.SetStateAsync(Active());
        await harness.SetPolicyAsync(new MemoryEmbeddingPolicy(Dimensions: 16));

        var result = await admin.StartAsync(Tenant, MemoryReindexMode.Reindex, null, false, "admin-1", true, Ct);

        Assert.True(result.Started);
        Assert.Equal(16, result.Run!.Target.Dimensions);
    }

    [Fact]
    public async Task AReindex_ToTheEmbeddingInUse_IsRefused_AsAreTenantsWithoutVectors()
    {
        var (harness, _, admin) = Rig();
        var none = await admin.StartAsync(Tenant, MemoryReindexMode.Reindex, new MemoryEmbeddingPolicy(Dimensions: 8), true, "a", true, Ct);
        Assert.Equal(MemoryReindexStartOutcome.NothingToReindex, none.Outcome);
        Assert.Contains("No vector", none.Message);

        await harness.SetStateAsync(Active());
        var same = await admin.StartAsync(Tenant, MemoryReindexMode.Reindex, new MemoryEmbeddingPolicy(Dimensions: 4), true, "a", true, Ct);
        Assert.Equal(MemoryReindexStartOutcome.NothingToReindex, same.Outcome);
        Assert.Contains("nothing to re-embed", same.Message);
        Assert.Null((await harness.States.GetAsync(Tenant, Ct))!.Run);
    }

    [Fact]
    public async Task ASecondRun_WhileOneIsActive_IsRefused()
    {
        var (harness, _, admin) = Rig();
        await harness.SetStateAsync(Active());
        await admin.StartAsync(Tenant, MemoryReindexMode.Reindex, new MemoryEmbeddingPolicy(Dimensions: 8), true, "a", true, Ct);

        var second = await admin.StartAsync(Tenant, MemoryReindexMode.Reindex, new MemoryEmbeddingPolicy(Dimensions: 16), true, "a", true, Ct);
        var backfill = await admin.StartAsync(Tenant, MemoryReindexMode.Backfill, null, false, "a", true, Ct);

        Assert.Equal(MemoryReindexStartOutcome.AlreadyRunning, second.Outcome);
        Assert.Equal(MemoryReindexStartOutcome.AlreadyRunning, backfill.Outcome);
        Assert.Equal(8, (await harness.Policies.GetAsync(Tenant, Ct)).Embedding!.Dimensions);
    }

    [Fact]
    public async Task ABackfill_NeedsAnActiveVectorTier_AndRecordsTheProfileOfATenantThatWroteNoVector()
    {
        var (harness, _, admin) = Rig();

        var inactive = await admin.StartAsync(Tenant, MemoryReindexMode.Backfill, null, false, "a", vectorTierActive: false, Ct);
        Assert.Equal(MemoryReindexStartOutcome.VectorTierInactive, inactive.Outcome);

        var started = await admin.StartAsync(Tenant, MemoryReindexMode.Backfill, null, false, "a", vectorTierActive: true, Ct);

        Assert.True(started.Started);
        var state = (await harness.States.GetAsync(Tenant, Ct))!;
        Assert.Equal(4, state.Active!.Dimensions);
        Assert.Equal(state.Active, state.Run!.Target);
        Assert.Equal(MemoryReindexMode.Backfill, state.Run.Mode);
    }

    [Fact]
    public async Task AGenerationNumber_IsNeverReused_AfterACancelledRun()
    {
        var (harness, _, admin) = Rig();
        await harness.SetStateAsync(Active());
        var first = await admin.StartAsync(Tenant, MemoryReindexMode.Reindex, new MemoryEmbeddingPolicy(Dimensions: 8), true, "a", true, Ct);
        Assert.Equal(1, first.Run!.Target.Generation);
        // The service ended the run as cancelled.
        var state = (await harness.States.GetAsync(Tenant, Ct))!;
        await harness.States.UpsertAsync(state with { Run = state.Run! with { State = MemoryReindexState.Cancelled } }, Ct);

        var second = await admin.StartAsync(Tenant, MemoryReindexMode.Reindex, new MemoryEmbeddingPolicy(Dimensions: 16), true, "a", true, Ct);

        Assert.Equal(2, second.Run!.Target.Generation);
    }

    [Fact]
    public async Task WhenThePolicyCannotBeSaved_TheRecordedRunIsCancelled_AndTheErrorIsRaised()
    {
        var (harness, policies, admin) = Rig();
        await harness.SetStateAsync(Active());
        policies.FailUpserts = true;

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await admin.StartAsync(Tenant, MemoryReindexMode.Reindex, new MemoryEmbeddingPolicy(Dimensions: 8), true, "a", true, Ct));

        var run = (await harness.States.GetAsync(Tenant, Ct))!.Run!;
        Assert.Equal(MemoryReindexState.Cancelled, run.State);
        Assert.Null((await harness.Policies.GetAsync(Tenant, Ct)).Embedding);
    }

    [Fact]
    public async Task Cancel_MarksTheRun_IsIdempotent_AndReturnsNullWhenThereIsNothingToCancel()
    {
        var (harness, _, admin) = Rig();
        Assert.Null(await admin.CancelAsync(Tenant, Ct));
        await harness.SetStateAsync(Active());
        await admin.StartAsync(Tenant, MemoryReindexMode.Reindex, new MemoryEmbeddingPolicy(Dimensions: 8), true, "a", true, Ct);

        var first = await admin.CancelAsync(Tenant, Ct);
        var again = await admin.CancelAsync(Tenant, Ct);

        Assert.True(first!.CancelRequested);
        Assert.Equal(MemoryReindexState.Pending, first.State);
        Assert.True(again!.CancelRequested);
        Assert.True((await harness.States.GetAsync(Tenant, Ct))!.Run!.CancelRequested);
    }

    [Fact]
    public async Task Cancel_OfAFailedRun_MakesItRunnableSoTheServiceCanCleanUp()
    {
        var (harness, _, admin) = Rig();
        var now = harness.Clock.GetUtcNow();
        var failed = new MemoryReindexRun("run-1", MemoryReindexMode.Reindex, Active(1, 8), MemoryReindexState.Failed, now, now, "a")
        {
            ErrorCode = "jobs_dead"
        };
        await harness.SetStateAsync(Active(), failed);

        var cancelled = await admin.CancelAsync(Tenant, Ct);

        Assert.Equal(MemoryReindexState.Running, cancelled!.State);
        Assert.True(cancelled.CancelRequested);
        Assert.Null(cancelled.ErrorCode);
        Assert.Null(cancelled.LeaseUntil);
    }

    [Fact]
    public async Task Requeue_PutsFailedJobsBack_AndOnlyAFailedRunOfDeadJobsIsResumed()
    {
        var (harness, _, admin) = Rig();
        await harness.SetStateAsync(Active());
        var now = harness.Clock.GetUtcNow();
        await harness.Jobs.EnqueueAsync(
            new MemoryVectorJob(MemoryVectorJob.BuildId(Tenant, "m1", 0), Tenant, "user-1", "m1", 0, MemoryVectorJobKind.Write,
                MemoryVectorJobState.Dead, 8, now, now, now) { ErrorCode = "provider_error" },
            Ct);

        var (queued, resumed) = await admin.RequeueAsync(Tenant, null, 1000, Ct);

        Assert.Equal(1, queued);
        Assert.False(resumed);
        var job = (await harness.Jobs.GetAsync(Tenant, MemoryVectorJob.BuildId(Tenant, "m1", 0), Ct))!;
        Assert.Equal(MemoryVectorJobState.Pending, job.State);
        Assert.Equal(0, job.Attempts);
    }

    [Fact]
    public async Task Status_ReportsTheRunWithTheProgressOfItsGenerationAndTheQueueOfTheTenant()
    {
        var (harness, _, admin) = Rig();
        await harness.SetStateAsync(Active());
        var started = await admin.StartAsync(Tenant, MemoryReindexMode.Reindex, new MemoryEmbeddingPolicy(Dimensions: 8), true, "a", true, Ct);
        var state = (await harness.States.GetAsync(Tenant, Ct))!;
        await harness.States.UpsertAsync(
            state with { Run = state.Run! with { Enqueued = 10, State = MemoryReindexState.Running, EnumerationDone = true }, UpdatedAt = harness.Clock.GetUtcNow() }, Ct);
        var now = harness.Clock.GetUtcNow();
        MemoryVectorJob Job(string id, int generation, MemoryVectorJobState jobState)
            => new(MemoryVectorJob.BuildId(Tenant, id, generation), Tenant, "user-1", id, generation, MemoryVectorJobKind.Reindex, jobState, 0, now, now, now);
        await harness.Jobs.EnqueueAsync(Job("a", 1, MemoryVectorJobState.Pending), Ct);
        await harness.Jobs.EnqueueAsync(Job("b", 1, MemoryVectorJobState.Failed), Ct);
        await harness.Jobs.EnqueueAsync(Job("c", 1, MemoryVectorJobState.Dead), Ct);
        await harness.Jobs.EnqueueAsync(Job("d", 0, MemoryVectorJobState.Dead), Ct);

        var status = await admin.GetStatusAsync(Tenant, Ct);

        Assert.Equal(started.Run!.Id, status.Run!.Id);
        var progress = status.Progress!;
        Assert.Equal((10, 1, 0, 1, 1), (progress.Enqueued, progress.Pending, progress.Running, progress.Failed, progress.Dead));
        Assert.Equal(7, progress.Done);
        Assert.Equal(70d, progress.Percent);
        Assert.Equal((1, 1, 2), (status.Queue.Pending, status.Queue.Failed, status.Queue.Dead));
        Assert.Equal(7, status.Queue.DeadRetentionDays);
        Assert.NotNull(status.Queue.OldestPendingHostWide);
        Assert.NotNull(status.Policy.Pending);
        Assert.True(status.Policy.HasVectorData);
    }

    [Fact]
    public async Task Status_OfATenantWithoutARun_HasNoRunAndNoProgress()
    {
        var (_, _, admin) = Rig();

        var status = await admin.GetStatusAsync(Tenant, Ct);

        Assert.Null(status.Run);
        Assert.Null(status.Progress);
        Assert.Equal(0, status.Queue.Pending);
        Assert.False(status.Policy.HasVectorData);
    }
}
