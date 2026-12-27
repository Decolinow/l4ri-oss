using Lari.AI.Core.Memory.Vector;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IMemoryVectorJobStore"/> adapter must satisfy: idempotent enqueue, an atomic lease with
/// fair claiming across tenants, requeue of failed work, deletion for erasure (by memory, user and generation), the retention purge and
/// the queue statistics. Every method is scoped to its tenant.
/// </summary>
public abstract class MemoryVectorJobStoreContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private IMemoryVectorJobStore? _store;

    protected abstract Task<IMemoryVectorJobStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private static string Tenant() => "t-" + Guid.NewGuid().ToString("N")[..10];

    private static MemoryVectorJob Job(
        string tenant, string id, string memory = "m1", string user = "u1", int generation = 0,
        MemoryVectorJobState state = MemoryVectorJobState.Pending, DateTimeOffset? next = null, DateTimeOffset? updated = null,
        DateTimeOffset? created = null, MemoryVectorJobKind kind = MemoryVectorJobKind.Write)
        => new(id, tenant, user, memory, generation, kind, state, 0, next ?? Now, created ?? Now, updated ?? Now);

    [Fact]
    public async Task Enqueue_IsIdempotentForALiveJob_AndRestartsAFailedOrDeadOne()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;

        await store.EnqueueAsync(Job(tenant, "a"), ct);
        await store.EnqueueAsync(Job(tenant, "a") with { Attempts = 9, Reason = "again" }, ct);
        var kept = (await store.GetAsync(tenant, "a", ct))!;
        Assert.Equal((0, null), (kept.Attempts, kept.Reason));

        // A running or done job is kept as well.
        await store.UpdateAsync(Job(tenant, "a", state: MemoryVectorJobState.Done) with { Attempts = 1 }, ct);
        await store.EnqueueAsync(Job(tenant, "a"), ct);
        Assert.Equal((MemoryVectorJobState.Done, 1), ((await store.GetAsync(tenant, "a", ct))!.State, (await store.GetAsync(tenant, "a", ct))!.Attempts));

        foreach (var state in new[] { MemoryVectorJobState.Dead, MemoryVectorJobState.Failed })
        {
            await store.UpdateAsync(Job(tenant, "a", state: state) with { Attempts = 5, ErrorCode = "provider_error" }, ct);
            await store.EnqueueAsync(Job(tenant, "a") with { Reason = "restarted" }, ct);

            var job = (await store.GetAsync(tenant, "a", ct))!;
            Assert.Equal((MemoryVectorJobState.Pending, 0, null, "restarted"), (job.State, job.Attempts, job.ErrorCode, job.Reason));
        }
    }

    [Fact]
    public async Task Enqueue_TreatsTheSameMemoryInAnotherGenerationOrTenantAsAnotherJob()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var other = Tenant();
        var ct = TestContext.Current.CancellationToken;
        var gen0 = MemoryVectorJob.BuildId(tenant, "m1", 0);
        var gen1 = MemoryVectorJob.BuildId(tenant, "m1", 1);

        await store.EnqueueAsync(Job(tenant, gen0, "m1", generation: 0), ct);
        await store.EnqueueAsync(Job(tenant, gen1, "m1", generation: 1, kind: MemoryVectorJobKind.Reindex), ct);
        await store.EnqueueAsync(Job(other, gen0, "m1", generation: 0), ct);

        Assert.Equal(0, (await store.GetAsync(tenant, gen0, ct))!.Generation);
        Assert.Equal((1, MemoryVectorJobKind.Reindex), ((await store.GetAsync(tenant, gen1, ct))!.Generation, (await store.GetAsync(tenant, gen1, ct))!.Kind));
        Assert.Null(await store.GetAsync(other, gen1, ct));
        Assert.Equal(other, (await store.GetAsync(other, gen0, ct))!.TenantId);
        Assert.Null(await store.GetAsync(tenant, "missing", ct));
    }

    [Fact]
    public async Task Job_RoundTripsEveryField()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        var job = new MemoryVectorJob("a", tenant, "u9", "m9", 3, MemoryVectorJobKind.Backfill, MemoryVectorJobState.Pending, 2, Now.AddMinutes(3), Now.AddMinutes(-2), Now.AddMinutes(-1))
        {
            ErrorCode = "budget_blocked",
            Reason = "backfill",
            AgentId = "agent-1",
            AgentName = "Support",
            SessionId = "session-1",
            RunId = "run-1"
        };

        await store.EnqueueAsync(job, ct);

        var read = (await store.GetAsync(tenant, "a", ct))!;
        Assert.Equal(job.Id, read.Id);
        Assert.Equal((tenant, "u9", "m9", 3, MemoryVectorJobKind.Backfill, MemoryVectorJobState.Pending, 2), (read.TenantId, read.UserId, read.MemoryId, read.Generation, read.Kind, read.State, read.Attempts));
        Assert.Equal((Now.AddMinutes(3), Now.AddMinutes(-2), Now.AddMinutes(-1)), (read.NextAttemptAt, read.CreatedAt, read.UpdatedAt));
        Assert.Equal(("budget_blocked", "backfill", "agent-1", "Support", "session-1", "run-1"), (read.ErrorCode, read.Reason, read.AgentId, read.AgentName, read.SessionId, read.RunId));
        Assert.Null(read.LeaseUntil);
    }

    [Fact]
    public async Task Claim_LeasesDueJobsOnce_AndTakesAnExpiredLeaseAgain()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.EnqueueAsync(Job(tenant, "a", "m1"), ct);
        await store.EnqueueAsync(Job(tenant, "later", "m2", next: Now.AddHours(1)), ct);
        await store.EnqueueAsync(Job(tenant, "done", "m3", state: MemoryVectorJobState.Done), ct);
        await store.EnqueueAsync(Job(tenant, "dead", "m4", state: MemoryVectorJobState.Dead), ct);

        var first = await store.ClaimDueAsync(Now, Now.AddMinutes(5), 1000, ct);

        var claimed = Assert.Single(first, job => job.TenantId == tenant);
        Assert.Equal(("a", MemoryVectorJobState.Running), (claimed.Id, claimed.State));
        Assert.Equal(Now.AddMinutes(5), claimed.LeaseUntil);
        Assert.DoesNotContain(await store.ClaimDueAsync(Now.AddMinutes(1), Now.AddMinutes(6), 1000, ct), job => job.TenantId == tenant);
        var again = await store.ClaimDueAsync(Now.AddMinutes(6), Now.AddMinutes(11), 1000, ct);
        Assert.Equal("a", Assert.Single(again, job => job.TenantId == tenant).Id);
        Assert.Equal(MemoryVectorJobState.Running, (await store.GetAsync(tenant, "a", ct))!.State);
        Assert.Equal(MemoryVectorJobState.Pending, (await store.GetAsync(tenant, "later", ct))!.State);
    }

    [Fact]
    public async Task Claim_TakesAFailedJobOnlyWhenItsNextAttemptIsDue()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.EnqueueAsync(Job(tenant, "retry", state: MemoryVectorJobState.Failed, next: Now.AddMinutes(10)), ct);

        Assert.DoesNotContain(await store.ClaimDueAsync(Now, Now.AddMinutes(5), 1000, ct), job => job.TenantId == tenant);
        var due = await store.ClaimDueAsync(Now.AddMinutes(10), Now.AddMinutes(15), 1000, ct);

        Assert.Equal("retry", Assert.Single(due, job => job.TenantId == tenant).Id);
    }

    [Fact]
    public async Task Claim_RespectsTheLimit_AndNeverHandsOutTheSameJobTwice()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 5; i++)
        {
            await store.EnqueueAsync(Job(tenant, $"j{i}", $"m{i}", next: Now.AddSeconds(-50 + i)), ct);
        }

        var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => store.ClaimDueAsync(Now, Now.AddMinutes(5), 2, ct).AsTask()));

        var mine = claims.SelectMany(batch => batch).Where(job => job.TenantId == tenant).Select(job => job.Id).ToList();
        Assert.Equal(mine.Count, mine.Distinct().Count());
        Assert.All(claims, batch => Assert.True(batch.Count <= 2));
        var rest = (await store.ClaimDueAsync(Now, Now.AddMinutes(5), 1000, ct)).Where(job => job.TenantId == tenant).Select(job => job.Id).ToList();
        Assert.Equal(5, mine.Count + rest.Count);
        Assert.Empty(mine.Intersect(rest));
    }

    [Fact]
    public async Task Claim_AlternatesBetweenTenants_SoABacklogCannotStarveAnother()
    {
        var store = RequireStore();
        var busy = Tenant();
        var quiet = Tenant();
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 4; i++)
        {
            await store.EnqueueAsync(Job(busy, $"b{i}", $"mb{i}", next: Now.AddSeconds(-100 + i)), ct);
        }

        await store.EnqueueAsync(Job(quiet, "q0", "mq0", next: Now.AddSeconds(-1)), ct);

        // Other tests may leave due jobs of their own tenants in a shared database: only these two tenants are judged.
        var claimed = (await store.ClaimDueAsync(Now, Now.AddMinutes(5), 1000, ct)).Where(job => job.TenantId == busy || job.TenantId == quiet).ToList();

        Assert.Equal(5, claimed.Count);
        var order = claimed.Select(job => job.TenantId).ToList();
        Assert.True(order.IndexOf(quiet) < 3, "the quiet tenant is served in the first round-robin turns, not after the whole backlog");
    }

    [Fact]
    public async Task Update_ClearsTheLease_AndStoresTheOutcome()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var other = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.EnqueueAsync(Job(tenant, "a"), ct);
        await store.EnqueueAsync(Job(other, "a"), ct);
        var claimed = (await store.ClaimDueAsync(Now, Now.AddMinutes(5), 1000, ct)).Single(job => job.TenantId == tenant);

        await store.UpdateAsync(
            claimed with
            {
                State = MemoryVectorJobState.Failed,
                Attempts = 1,
                NextAttemptAt = Now.AddMinutes(2),
                ErrorCode = "provider_error",
                UpdatedAt = Now.AddMinutes(1)
            },
            ct);

        var job = (await store.GetAsync(tenant, "a", ct))!;
        Assert.Equal((MemoryVectorJobState.Failed, 1, "provider_error", Now.AddMinutes(2)), (job.State, job.Attempts, job.ErrorCode, job.NextAttemptAt));
        Assert.Null(job.LeaseUntil);
        // The same job id of another tenant is untouched.
        Assert.Equal((MemoryVectorJobState.Running, 0), ((await store.GetAsync(other, "a", ct))!.State, (await store.GetAsync(other, "a", ct))!.Attempts));
    }

    [Fact]
    public async Task Update_OfAMissingJob_DoesNotCreateIt()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;

        await store.UpdateAsync(Job(tenant, "ghost", state: MemoryVectorJobState.Done), ct);

        Assert.Null(await store.GetAsync(tenant, "ghost", ct));
    }

    [Fact]
    public async Task Requeue_ResetsFailedAndDeadJobsOfTheTenant_Only()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var other = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.EnqueueAsync(Job(tenant, "done", "m0", state: MemoryVectorJobState.Done), ct);
        await store.EnqueueAsync(Job(tenant, "pending", "m9"), ct);
        foreach (var (id, state) in new[] { ("dead", MemoryVectorJobState.Dead), ("failed", MemoryVectorJobState.Failed) })
        {
            await store.EnqueueAsync(Job(tenant, id, id, state: state), ct);
            await store.UpdateAsync(Job(tenant, id, id, state: state) with { Attempts = 5, ErrorCode = "x" }, ct);
        }

        await store.EnqueueAsync(Job(other, "dead", "mo", state: MemoryVectorJobState.Dead), ct);

        Assert.Equal(2, await store.RequeueAsync(tenant, null, 100, Now, ct));

        Assert.Equal(MemoryVectorJobState.Done, (await store.GetAsync(tenant, "done", ct))!.State);
        var requeued = (await store.GetAsync(tenant, "dead", ct))!;
        Assert.Equal((MemoryVectorJobState.Pending, 0, null, Now), (requeued.State, requeued.Attempts, requeued.ErrorCode, requeued.NextAttemptAt));
        Assert.Equal(MemoryVectorJobState.Pending, (await store.GetAsync(tenant, "failed", ct))!.State);
        Assert.Equal(MemoryVectorJobState.Dead, (await store.GetAsync(other, "dead", ct))!.State);
        Assert.Equal(0, await store.RequeueAsync(other, ["done", "missing"], 10, Now, ct));
        Assert.Equal(1, await store.RequeueAsync(other, ["dead"], 10, Now, ct));
        Assert.Equal(0, await store.RequeueAsync(other, ["dead"], 10, Now, ct));
    }

    [Fact]
    public async Task Requeue_HonoursTheListedIdsAndTheLimit()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 4; i++)
        {
            await store.EnqueueAsync(Job(tenant, $"d{i}", $"m{i}", state: MemoryVectorJobState.Dead, updated: Now.AddMinutes(-i)), ct);
        }

        Assert.Equal(1, await store.RequeueAsync(tenant, ["d1", "d2"], 1, Now, ct));
        Assert.Equal(2, await store.RequeueAsync(tenant, null, 2, Now, ct));
        Assert.Equal(1, (await store.CountAsync(tenant, null, null, ct)).Get(MemoryVectorJobState.Dead));
        Assert.Equal(3, (await store.CountAsync(tenant, null, null, ct)).Get(MemoryVectorJobState.Pending));
        Assert.Equal(0, await store.RequeueAsync(tenant, null, 0, Now, ct));
        Assert.Equal(1, (await store.CountAsync(tenant, null, null, ct)).Get(MemoryVectorJobState.Dead));
    }

    [Fact]
    public async Task ListAndCount_FilterByStateUserAndGeneration_AndStayInTheTenant()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var other = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.EnqueueAsync(Job(tenant, "a", "m1"), ct);
        await store.EnqueueAsync(Job(tenant, "b", "m2", "u2", generation: 1, kind: MemoryVectorJobKind.Reindex), ct);
        await store.EnqueueAsync(Job(tenant, "c", "m3", generation: 1, state: MemoryVectorJobState.Dead, updated: Now.AddMinutes(-3)), ct);
        await store.EnqueueAsync(Job(tenant, "d", "m4", "u2", state: MemoryVectorJobState.Done, updated: Now.AddMinutes(-2)), ct);
        await store.EnqueueAsync(Job(tenant, "e", "m5", generation: 1, state: MemoryVectorJobState.Done, updated: Now.AddMinutes(-1)), ct);
        await store.EnqueueAsync(Job(other, "x", "mx", generation: 1), ct);

        var all = await store.CountAsync(tenant, null, null, ct);
        Assert.Equal((2, 1, 2), (all.Get(MemoryVectorJobState.Pending), all.Get(MemoryVectorJobState.Dead), all.Get(MemoryVectorJobState.Done)));
        var generationOne = await store.CountAsync(tenant, null, 1, ct);
        Assert.Equal((1, 1, 1, 3), (generationOne.Get(MemoryVectorJobState.Pending), generationOne.Get(MemoryVectorJobState.Dead), generationOne.Get(MemoryVectorJobState.Done), generationOne.ByState.Values.Sum()));
        var userTwo = await store.CountAsync(tenant, "u2", null, ct);
        Assert.Equal((1, 1, 2), (userTwo.Get(MemoryVectorJobState.Pending), userTwo.Get(MemoryVectorJobState.Done), userTwo.ByState.Values.Sum()));
        Assert.Equal(1, (await store.CountAsync(tenant, "u2", 1, ct)).ByState.Values.Sum());
        Assert.Equal(0, (await store.CountAsync(tenant, null, 7, ct)).ByState.Values.Sum());
        Assert.Equal(1, (await store.CountAsync(other, null, null, ct)).ByState.Values.Sum());

        Assert.Equal(["a", "b", "c", "d", "e"], (await store.ListAsync(tenant, null, null, null, 10, 0, ct)).Select(job => job.Id).Order().ToArray());
        Assert.Equal(["a", "b", "c", "d", "e"], (await store.ListAsync(tenant, null, [], null, 10, 0, ct)).Select(job => job.Id).Order().ToArray());
        Assert.Equal(["b", "c", "e"], (await store.ListAsync(tenant, null, null, 1, 10, 0, ct)).Select(job => job.Id).Order().ToArray());
        Assert.Equal(["d"], (await store.ListAsync(tenant, null, [MemoryVectorJobState.Dead, MemoryVectorJobState.Done], 0, 10, 0, ct)).Select(job => job.Id).Order().ToArray());
        Assert.Equal(["c", "d", "e"], (await store.ListAsync(tenant, null, [MemoryVectorJobState.Dead, MemoryVectorJobState.Done], null, 10, 0, ct)).Select(job => job.Id).Order().ToArray());
        Assert.Equal(["c"], (await store.ListAsync(tenant, null, [MemoryVectorJobState.Dead], 1, 10, 0, ct)).Select(job => job.Id).ToArray());
        Assert.Equal(["b", "d"], (await store.ListAsync(tenant, "u2", null, null, 10, 0, ct)).Select(job => job.Id).Order().ToArray());
        Assert.Equal(["x"], (await store.ListAsync(other, null, null, null, 10, 0, ct)).Select(job => job.Id).ToArray());
    }

    [Fact]
    public async Task List_PagesNewestFirstWithOffset()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 5; i++)
        {
            await store.EnqueueAsync(Job(tenant, $"j{i}", $"m{i}", updated: Now.AddMinutes(i)), ct);
        }

        Assert.Equal(["j4", "j3"], (await store.ListAsync(tenant, null, null, null, 2, 0, ct)).Select(job => job.Id).ToArray());
        Assert.Equal(["j2", "j1"], (await store.ListAsync(tenant, null, null, null, 2, 2, ct)).Select(job => job.Id).ToArray());
        Assert.Equal(["j0"], (await store.ListAsync(tenant, null, null, null, 2, 4, ct)).Select(job => job.Id).ToArray());
        Assert.Empty(await store.ListAsync(tenant, null, null, null, 2, 5, ct));
        Assert.Empty(await store.ListAsync(tenant, null, null, null, 0, 0, ct));
    }

    [Fact]
    public async Task Delete_ForMemoryUserAndGeneration_IsScopedToTheTenant()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var other = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.EnqueueAsync(Job(tenant, MemoryVectorJob.BuildId(tenant, "m1", 0), "m1", generation: 0), ct);
        await store.EnqueueAsync(Job(tenant, MemoryVectorJob.BuildId(tenant, "m1", 1), "m1", generation: 1), ct);
        await store.EnqueueAsync(Job(tenant, MemoryVectorJob.BuildId(tenant, "m2", 1), "m2", "u2", generation: 1), ct);
        await store.EnqueueAsync(Job(tenant, MemoryVectorJob.BuildId(tenant, "m3", 2), "m3", "u2", generation: 2), ct);
        await store.EnqueueAsync(Job(other, MemoryVectorJob.BuildId(other, "m1", 0), "m1", generation: 0), ct);
        await store.EnqueueAsync(Job(other, MemoryVectorJob.BuildId(other, "m2", 1), "m2", "u2", generation: 1), ct);

        // Both generations of the memory go; the same memory id of another tenant stays.
        Assert.Equal(2, await store.DeleteForMemoryAsync(tenant, "m1", ct));
        Assert.Equal(0, await store.DeleteForMemoryAsync(tenant, "m1", ct));
        Assert.Equal(1, (await store.CountAsync(other, "u1", null, ct)).ByState.Values.Sum());

        Assert.Equal(0, await store.DeleteForGenerationAsync(tenant, 9, ct));
        Assert.Equal(1, await store.DeleteForGenerationAsync(tenant, 2, ct));
        Assert.Equal(1, (await store.CountAsync(other, "u2", 1, ct)).ByState.Values.Sum());

        Assert.Equal(1, await store.DeleteForUserAsync(tenant, "u2", ct));
        Assert.Equal(0, (await store.CountAsync(tenant, null, null, ct)).ByState.Values.Sum());
        Assert.Equal(2, (await store.CountAsync(other, null, null, ct)).ByState.Values.Sum());

        Assert.Equal(1, await store.DeleteForGenerationAsync(other, 1, ct));
        Assert.Equal(1, await store.DeleteForUserAsync(other, "u1", ct));
        Assert.Equal(0, await store.DeleteForUserAsync(other, "u1", ct));
    }

    [Fact]
    public async Task Purge_RemovesTheListedStatesOlderThanTheCutoff_Only()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.EnqueueAsync(Job(tenant, "oldDead", "m1", state: MemoryVectorJobState.Dead, updated: Now.AddDays(-8)), ct);
        await store.EnqueueAsync(Job(tenant, "newDead", "m2", state: MemoryVectorJobState.Dead, updated: Now.AddDays(-1)), ct);
        await store.EnqueueAsync(Job(tenant, "oldDone", "m3", state: MemoryVectorJobState.Done, updated: Now.AddDays(-30)), ct);
        await store.EnqueueAsync(Job(tenant, "oldPending", "m4", updated: Now.AddDays(-30)), ct);

        var purged = await store.PurgeAsync([MemoryVectorJobState.Failed, MemoryVectorJobState.Dead], Now.AddDays(-7), ct);

        Assert.True(purged >= 1);
        Assert.Null(await store.GetAsync(tenant, "oldDead", ct));
        Assert.NotNull(await store.GetAsync(tenant, "newDead", ct));
        Assert.NotNull(await store.GetAsync(tenant, "oldDone", ct));
        Assert.NotNull(await store.GetAsync(tenant, "oldPending", ct));

        Assert.True(await store.PurgeAsync([MemoryVectorJobState.Done], Now.AddDays(-7), ct) >= 1);
        Assert.Null(await store.GetAsync(tenant, "oldDone", ct));
        Assert.NotNull(await store.GetAsync(tenant, "oldPending", ct));
    }

    [Fact]
    public async Task QueueStats_CountPendingJobs_AndReportTheOldestCreationTime()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        var before = await store.GetQueueStatsAsync(ct);

        // A creation time older than anything another test leaves in a shared database.
        var oldest = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await store.EnqueueAsync(Job(tenant, "young", "m1", created: Now), ct);
        await store.EnqueueAsync(Job(tenant, "old", "m2", created: oldest), ct);
        await store.EnqueueAsync(Job(tenant, "done", "m3", state: MemoryVectorJobState.Done, created: oldest.AddYears(-1)), ct);
        await store.EnqueueAsync(Job(tenant, "dead", "m4", state: MemoryVectorJobState.Dead, created: oldest.AddYears(-1)), ct);

        var stats = await store.GetQueueStatsAsync(ct);

        Assert.Equal(before.Pending + 2, stats.Pending);
        Assert.Equal(oldest, stats.OldestPending);

        await store.DeleteForUserAsync(tenant, "u1", ct);
        var after = await store.GetQueueStatsAsync(ct);
        Assert.Equal(before.Pending, after.Pending);
        Assert.Equal(before.OldestPending, after.OldestPending);
    }

    private IMemoryVectorJobStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
