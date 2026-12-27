using Lari.AI.Core.Memory.Graph;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IMemoryGraphJobStore"/> adapter must satisfy: idempotent enqueue, an atomic lease with
/// fair claiming across tenants, requeue of failed work, deletion for erasure and the retention purge.
/// </summary>
public abstract class MemoryGraphJobStoreContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private IMemoryGraphJobStore? _store;

    protected abstract Task<IMemoryGraphJobStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private static string Tenant() => "t-" + Guid.NewGuid().ToString("N")[..10];

    private static MemoryGraphJob Job(
        string tenant, string id, string memory = "m1", string user = "u1", MemoryGraphJobState state = MemoryGraphJobState.Pending,
        DateTimeOffset? next = null, DateTimeOffset? updated = null)
        => new(id, tenant, user, memory, "hash", "v1", state, 0, next ?? Now, Now, updated ?? Now);

    [Fact]
    public async Task Enqueue_IsIdempotentForALiveJob_AndRestartsAFailedOne()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;

        await store.EnqueueAsync(Job(tenant, "a"), ct);
        await store.EnqueueAsync(Job(tenant, "a") with { Attempts = 9 }, ct);
        Assert.Equal(0, (await store.GetAsync(tenant, "a", ct))!.Attempts);

        await store.UpdateAsync(Job(tenant, "a", state: MemoryGraphJobState.Dead) with { Attempts = 5, ErrorCode = "provider_error" }, ct);
        await store.EnqueueAsync(Job(tenant, "a"), ct);

        var job = (await store.GetAsync(tenant, "a", ct))!;
        Assert.Equal((MemoryGraphJobState.Pending, 0, null), (job.State, job.Attempts, job.ErrorCode));
    }

    [Fact]
    public async Task Claim_LeasesDueJobsOnce_AndTakesAnExpiredLeaseAgain()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.EnqueueAsync(Job(tenant, "a", "m1"), ct);
        await store.EnqueueAsync(Job(tenant, "later", "m2", next: Now.AddHours(1)), ct);

        var first = await store.ClaimDueAsync(Now, Now.AddMinutes(5), 1000, ct);

        var claimed = Assert.Single(first, job => job.TenantId == tenant);
        Assert.Equal(("a", MemoryGraphJobState.Running), (claimed.Id, claimed.State));
        Assert.Equal(Now.AddMinutes(5), claimed.LeaseUntil);
        Assert.DoesNotContain(await store.ClaimDueAsync(Now.AddMinutes(1), Now.AddMinutes(6), 1000, ct), job => job.TenantId == tenant);
        var again = await store.ClaimDueAsync(Now.AddMinutes(6), Now.AddMinutes(11), 1000, ct);
        Assert.Equal("a", Assert.Single(again, job => job.TenantId == tenant).Id);
        Assert.Equal(MemoryGraphJobState.Running, (await store.GetAsync(tenant, "a", ct))!.State);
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
        var ct = TestContext.Current.CancellationToken;
        await store.EnqueueAsync(Job(tenant, "a"), ct);
        var claimed = (await store.ClaimDueAsync(Now, Now.AddMinutes(5), 1000, ct)).Single(job => job.TenantId == tenant);

        await store.UpdateAsync(
            claimed with
            {
                State = MemoryGraphJobState.Done,
                Attempts = 1,
                Counts = new ExtractionStats(ModelEntities: 3, StoredNegated: 1, Calls: 2, InputTokens: 120, OutputTokens: 30),
                UpdatedAt = Now.AddMinutes(1)
            },
            ct);

        var job = (await store.GetAsync(tenant, "a", ct))!;
        Assert.Equal((MemoryGraphJobState.Done, 1), (job.State, job.Attempts));
        Assert.Null(job.LeaseUntil);
        Assert.Equal((3, 1, 2, 120, 30), (job.Counts!.ModelEntities, job.Counts.StoredNegated, job.Counts.Calls, job.Counts.InputTokens, job.Counts.OutputTokens));
    }

    [Fact]
    public async Task Requeue_ResetsFailedDeadAndSkippedJobsOfTheScope_Only()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var other = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.EnqueueAsync(Job(tenant, "done", "m0", state: MemoryGraphJobState.Done), ct);
        foreach (var (id, state) in new[] { ("dead", MemoryGraphJobState.Dead), ("budget", MemoryGraphJobState.SkippedBudget), ("failed", MemoryGraphJobState.Failed) })
        {
            await store.EnqueueAsync(Job(tenant, id, id, state: state), ct);
            await store.UpdateAsync(Job(tenant, id, id, state: state) with { Attempts = 5, ErrorCode = "x" }, ct);
        }

        await store.EnqueueAsync(Job(other, "dead", "mo", state: MemoryGraphJobState.Dead), ct);

        Assert.Equal(3, await store.RequeueAsync(tenant, null, null, 100, Now, ct));

        Assert.Equal(MemoryGraphJobState.Done, (await store.GetAsync(tenant, "done", ct))!.State);
        var requeued = (await store.GetAsync(tenant, "dead", ct))!;
        Assert.Equal((MemoryGraphJobState.Pending, 0, null), (requeued.State, requeued.Attempts, requeued.ErrorCode));
        Assert.Equal(MemoryGraphJobState.Dead, (await store.GetAsync(other, "dead", ct))!.State);
        Assert.Equal(1, await store.RequeueAsync(other, "u1", ["dead"], 10, Now, ct));
        Assert.Equal(0, await store.RequeueAsync(other, "u1", ["dead"], 10, Now, ct));
    }

    [Fact]
    public async Task ListCountDeleteAndPurge_AreScopedAndOrdered()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.EnqueueAsync(Job(tenant, "a", "m1"), ct);
        await store.EnqueueAsync(Job(tenant, "b", "m2", "u2"), ct);
        await store.EnqueueAsync(Job(tenant, "old", "m3", state: MemoryGraphJobState.Dead, updated: Now.AddDays(-8)), ct);
        await store.EnqueueAsync(Job(tenant, "new", "m4", state: MemoryGraphJobState.Dead, updated: Now.AddDays(-1)), ct);
        await store.EnqueueAsync(Job(tenant, "oldDone", "m5", state: MemoryGraphJobState.Done, updated: Now.AddDays(-30)), ct);

        var counts = await store.CountAsync(tenant, null, ct);
        Assert.Equal((2, 2, 1), (counts.Get(MemoryGraphJobState.Pending), counts.Get(MemoryGraphJobState.Dead), counts.Get(MemoryGraphJobState.Done)));
        Assert.Equal(1, (await store.CountAsync(tenant, "u2", ct)).Get(MemoryGraphJobState.Pending));
        Assert.Equal(["a", "b", "new", "old", "oldDone"], (await store.ListAsync(tenant, null, null, 10, 0, ct)).Select(job => job.Id).Order().ToArray());
        Assert.Empty(await store.ListAsync(tenant, null, null, 0, 0, ct));
        Assert.Equal(0, await store.RequeueAsync(tenant, null, null, 0, Now, ct));
        Assert.Equal(2, (await store.CountAsync(tenant, null, ct)).Get(MemoryGraphJobState.Dead));
        Assert.Equal(2, (await store.ListAsync(tenant, null, [MemoryGraphJobState.Dead], 10, 0, ct)).Count);
        Assert.Single(await store.ListAsync(tenant, "u2", null, 10, 0, ct));
        Assert.Single(await store.ListAsync(tenant, null, null, 1, 1, ct));

        var purged = await store.PurgeAsync([MemoryGraphJobState.Failed, MemoryGraphJobState.Dead], Now.AddDays(-7), ct);
        Assert.True(purged >= 1);
        Assert.Null(await store.GetAsync(tenant, "old", ct));
        Assert.NotNull(await store.GetAsync(tenant, "new", ct));
        Assert.NotNull(await store.GetAsync(tenant, "oldDone", ct));

        Assert.Equal("m4", (await store.GetByMemoryAsync(tenant, "m4", ct))!.MemoryId);
        Assert.Equal(1, await store.DeleteForMemoryAsync(tenant, "m1", ct));
        Assert.Equal(1, await store.DeleteForUserAsync(tenant, "u2", ct));
        Assert.Null(await store.GetByMemoryAsync(tenant, "m2", ct));
    }

    private IMemoryGraphJobStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
