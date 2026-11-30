using Lari.AI.Core.Memory.Vector;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IMemoryEmbeddingStateStore"/> adapter must satisfy: one state per tenant that round-trips
/// the active profile and the re-embedding run, an optimistic replace on the time of last change (also for the first insert), an
/// atomic lease on a due run so two workers never get the same one, and the listing of the states that have a run. Each test uses a
/// fresh random tenant id so adapters that share infrastructure stay isolated.
/// </summary>
public abstract class MemoryEmbeddingStateStoreContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private IMemoryEmbeddingStateStore? _store;

    protected abstract Task<IMemoryEmbeddingStateStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private static string Tenant() => "t-" + Guid.NewGuid().ToString("N")[..10];

    private static MemoryEmbeddingProfile Profile(int generation = 0, string? module = "openai", string? model = "text-embedding-3-small", int dimensions = 1536)
        => new(module, model, dimensions, generation);

    private static MemoryReindexRun Run(
        MemoryReindexState state = MemoryReindexState.Pending, string id = "run-1", DateTimeOffset? created = null)
        => new(id, MemoryReindexMode.Reindex, Profile(1, "ollama", "nomic-embed-text", 768), state, created ?? Now, created ?? Now, "admin@example.test");

    private static MemoryEmbeddingState State(string tenant, MemoryReindexRun? run = null, MemoryEmbeddingProfile? active = null, DateTimeOffset? updated = null)
        => new(tenant, active ?? Profile(), run, updated ?? Now);

    [Fact]
    public async Task GetAsync_ForUnknownTenant_ReturnsNull()
    {
        var store = RequireStore();

        Assert.Null(await store.GetAsync(Tenant(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsEveryField()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        var run = new MemoryReindexRun("run-7", MemoryReindexMode.Backfill, Profile(4, null, null, 384), MemoryReindexState.Running, Now.AddHours(-2), Now.AddMinutes(-5), "owner")
        {
            Enqueued = 123_456_789_012,
            Cursor = "2026-05-30T08:00:00.0000000+00:00|memory-42",
            EnumerationDone = true,
            CancelRequested = true,
            LeaseUntil = Now.AddMinutes(5),
            CompletedAt = Now.AddMinutes(-1),
            ErrorCode = "jobs_dead"
        };
        var state = new MemoryEmbeddingState(tenant, Profile(3, "openai", "text-embedding-3-large", 3072), run, Now.AddMinutes(-5));

        await store.UpsertAsync(state, ct);

        var read = (await store.GetAsync(tenant, ct))!;
        Assert.Equal(("openai", "text-embedding-3-large", 3072, 3), (read.Active!.Module, read.Active.Model, read.Active.Dimensions, read.Active.Generation));
        Assert.Equal(Now.AddMinutes(-5), read.UpdatedAt);
        var readRun = read.Run!;
        Assert.Equal(("run-7", MemoryReindexMode.Backfill, MemoryReindexState.Running, "owner"), (readRun.Id, readRun.Mode, readRun.State, readRun.StartedBy));
        Assert.Equal((null, null, 384, 4), (readRun.Target.Module, readRun.Target.Model, readRun.Target.Dimensions, readRun.Target.Generation));
        Assert.Equal((Now.AddHours(-2), Now.AddMinutes(-5)), (readRun.CreatedAt, readRun.UpdatedAt));
        Assert.Equal((123_456_789_012L, "2026-05-30T08:00:00.0000000+00:00|memory-42", true, true), (readRun.Enqueued, readRun.Cursor, readRun.EnumerationDone, readRun.CancelRequested));
        Assert.Equal((Now.AddMinutes(5), Now.AddMinutes(-1), "jobs_dead"), (readRun.LeaseUntil, readRun.CompletedAt, readRun.ErrorCode));
        Assert.True(readRun.IsActive);
    }

    [Fact]
    public async Task UpsertAsync_ReplacesTheState_AndAStateWithoutARunOrProfileIsKept()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertAsync(State(tenant, Run()), ct);

        await store.UpsertAsync(new MemoryEmbeddingState(tenant, null, null, Now.AddMinutes(1)), ct);

        var read = (await store.GetAsync(tenant, ct))!;
        Assert.Null(read.Active);
        Assert.Null(read.Run);
        Assert.Equal(Now.AddMinutes(1), read.UpdatedAt);

        await store.UpsertAsync(State(tenant, run: null, updated: Now.AddMinutes(2)), ct);
        read = (await store.GetAsync(tenant, ct))!;
        Assert.Equal(0, read.Active!.Generation);
        Assert.Null(read.Run);
    }

    [Fact]
    public async Task TenantIds_AreNormalisedAndIsolated()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var other = Tenant();
        var ct = TestContext.Current.CancellationToken;

        await store.UpsertAsync(State("  " + tenant.ToUpperInvariant() + " ", active: Profile(2)), ct);
        await store.UpsertAsync(State(other, active: Profile(5)), ct);

        Assert.Equal(2, (await store.GetAsync(tenant, ct))!.Active!.Generation);
        Assert.Equal(2, (await store.GetAsync(" " + tenant.ToUpperInvariant(), ct))!.Active!.Generation);
        Assert.Equal(5, (await store.GetAsync(other, ct))!.Active!.Generation);
        Assert.Null(await store.GetAsync(Tenant(), ct));
    }

    [Fact]
    public async Task TryReplace_WithNoExpectedTime_InsertsOnlyWhenTheTenantHasNoState()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;

        Assert.True(await store.TryReplaceAsync(State(tenant, active: Profile(1)), null, ct));
        Assert.False(await store.TryReplaceAsync(State(tenant, active: Profile(9)), null, ct));

        Assert.Equal(1, (await store.GetAsync(tenant, ct))!.Active!.Generation);
    }

    [Fact]
    public async Task TryReplace_WithTheCurrentTime_Replaces_AndWithAStaleTimeIsRefused()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertAsync(State(tenant, active: Profile(0), updated: Now), ct);

        Assert.True(await store.TryReplaceAsync(State(tenant, active: Profile(1), updated: Now.AddMinutes(1)), Now, ct));
        Assert.False(await store.TryReplaceAsync(State(tenant, active: Profile(2), updated: Now.AddMinutes(2)), Now, ct));
        Assert.True(await store.TryReplaceAsync(State(tenant, active: Profile(3), updated: Now.AddMinutes(3)), Now.AddMinutes(1), ct));

        var read = (await store.GetAsync(tenant, ct))!;
        Assert.Equal((3, Now.AddMinutes(3)), (read.Active!.Generation, read.UpdatedAt));
    }

    [Fact]
    public async Task TryReplace_OfATenantWithoutState_IsRefusedWhenATimeIsExpected_AndDoesNotCreateIt()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;

        Assert.False(await store.TryReplaceAsync(State(tenant), Now, ct));

        Assert.Null(await store.GetAsync(tenant, ct));
    }

    [Fact]
    public async Task TryReplace_FirstInsertRace_HasExactlyOneWinner()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(index => Task.Run(async () => await store.TryReplaceAsync(State(tenant, active: Profile(index)), null, ct), ct)));

        Assert.Equal(1, results.Count(won => won));
        Assert.NotNull(await store.GetAsync(tenant, ct));
    }

    [Fact]
    public async Task TryReplace_ConcurrentReplaceOfTheSameVersion_HasExactlyOneWinner()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertAsync(State(tenant, updated: Now), ct);

        var results = await Task.WhenAll(Enumerable.Range(1, 8)
            .Select(index => Task.Run(async () => await store.TryReplaceAsync(State(tenant, active: Profile(index), updated: Now.AddSeconds(index)), Now, ct), ct)));

        Assert.Equal(1, results.Count(won => won));
    }

    [Fact]
    public async Task ClaimRun_LeasesAPendingRunOnce_AndMarksItRunning()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertAsync(State(tenant, Run(MemoryReindexState.Pending)), ct);

        var claimed = await ClaimForAsync(store, tenant, Now, Now.AddMinutes(5), ct);

        Assert.NotNull(claimed);
        Assert.Equal(MemoryReindexState.Running, claimed.Run!.State);
        Assert.Equal(Now.AddMinutes(5), claimed.Run.LeaseUntil);
        Assert.Equal("run-1", claimed.Run.Id);
        Assert.Equal(0, claimed.Active!.Generation);
        var stored = (await store.GetAsync(tenant, ct))!;
        Assert.Equal((MemoryReindexState.Running, Now.AddMinutes(5)), (stored.Run!.State, stored.Run.LeaseUntil));
        Assert.Equal(claimed.UpdatedAt, stored.UpdatedAt);

        // The lease is held: nobody else gets the run, also not at a later time that is still inside it.
        Assert.Null(await ClaimForAsync(store, tenant, Now.AddMinutes(1), Now.AddMinutes(6), ct));
        Assert.Null(await ClaimForAsync(store, tenant, Now.AddMinutes(5), Now.AddMinutes(10), ct));
    }

    [Fact]
    public async Task ClaimRun_TakesARunningRunWhoseLeaseExpired_AndKeepsItsProgress()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        var running = Run(MemoryReindexState.Running) with { Enqueued = 40, Cursor = "c-40", LeaseUntil = Now.AddMinutes(5) };
        await store.UpsertAsync(State(tenant, running), ct);

        Assert.Null(await ClaimForAsync(store, tenant, Now.AddMinutes(1), Now.AddMinutes(6), ct));
        var claimed = await ClaimForAsync(store, tenant, Now.AddMinutes(6), Now.AddMinutes(11), ct);

        Assert.NotNull(claimed);
        Assert.Equal((MemoryReindexState.Running, 40L, "c-40", Now.AddMinutes(11)), (claimed.Run!.State, claimed.Run.Enqueued, claimed.Run.Cursor, claimed.Run.LeaseUntil));
    }

    [Fact]
    public async Task ClaimRun_TakesARunningRunWithoutALease()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertAsync(State(tenant, Run(MemoryReindexState.Running)), ct);

        var claimed = await ClaimForAsync(store, tenant, Now, Now.AddMinutes(5), ct);

        Assert.Equal(Now.AddMinutes(5), claimed!.Run!.LeaseUntil);
    }

    [Fact]
    public async Task ClaimRun_IgnoresFinishedRunsAndStatesWithoutARun()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenants = new Dictionary<MemoryReindexState, string>();
        foreach (var state in new[] { MemoryReindexState.Completed, MemoryReindexState.Cancelled, MemoryReindexState.Failed })
        {
            tenants[state] = Tenant();
            await store.UpsertAsync(State(tenants[state], Run(state)), ct);
        }

        var idle = Tenant();
        await store.UpsertAsync(State(idle), ct);

        foreach (var tenant in tenants.Values.Append(idle))
        {
            Assert.Null(await ClaimForAsync(store, tenant, Now.AddDays(1), Now.AddDays(2), ct));
        }
    }

    [Fact]
    public async Task ClaimRun_NeverHandsTheSameRunToTwoCallers()
    {
        var store = RequireStore();
        var tenant = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertAsync(State(tenant, Run(MemoryReindexState.Pending)), ct);

        var claims = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () => await ClaimForAsync(store, tenant, Now, Now.AddMinutes(5), ct), ct)));

        Assert.Single(claims, claim => claim is not null);
    }

    [Fact]
    public async Task ClaimRun_ServesDifferentTenantsToDifferentCallers()
    {
        var store = RequireStore();
        var first = Tenant();
        var second = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertAsync(State(first, Run(MemoryReindexState.Pending, "run-a", Now.AddMinutes(-2))), ct);
        await store.UpsertAsync(State(second, Run(MemoryReindexState.Pending, "run-b", Now.AddMinutes(-1))), ct);

        var seen = new List<string>();
        for (var i = 0; i < 100 && seen.Count < 2; i++)
        {
            var claimed = await store.ClaimRunAsync(Now, Now.AddMinutes(5), ct);
            if (claimed is null)
            {
                break;
            }

            if (claimed.Run!.Id is "run-a" or "run-b")
            {
                seen.Add(claimed.Run.Id);
            }
        }

        Assert.Equal(["run-a", "run-b"], seen.Order().ToArray());
    }

    [Fact]
    public async Task ListWithRuns_FiltersByRunState_AndStaysInTheStatesOfTheCaller()
    {
        var store = RequireStore();
        var pending = Tenant();
        var running = Tenant();
        var done = Tenant();
        var idle = Tenant();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertAsync(State(pending, Run(MemoryReindexState.Pending)), ct);
        await store.UpsertAsync(State(running, Run(MemoryReindexState.Running)), ct);
        await store.UpsertAsync(State(done, Run(MemoryReindexState.Completed)), ct);
        await store.UpsertAsync(State(idle), ct);

        var active = (await store.ListWithRunsAsync([MemoryReindexState.Pending, MemoryReindexState.Running], ct)).Select(state => state.TenantId).ToList();
        var completed = (await store.ListWithRunsAsync([MemoryReindexState.Completed], ct)).Select(state => state.TenantId).ToList();
        var cancelled = (await store.ListWithRunsAsync([MemoryReindexState.Cancelled], ct)).Select(state => state.TenantId).ToList();
        var none = (await store.ListWithRunsAsync([], ct)).Select(state => state.TenantId).ToList();

        Assert.Contains(pending, active);
        Assert.Contains(running, active);
        Assert.DoesNotContain(done, active);
        Assert.DoesNotContain(idle, active);
        Assert.Contains(done, completed);
        Assert.DoesNotContain(pending, completed);
        Assert.DoesNotContain(pending, cancelled);
        Assert.DoesNotContain(done, cancelled);
        Assert.Empty(none);
    }

    [Fact]
    public async Task PendingPurges_RoundTrip_AreListed_AndLeaveTheListWhenCleared()
    {
        var store = RequireStore();
        var withPurges = Tenant();
        var without = Tenant();
        var ct = TestContext.Current.CancellationToken;
        var purges = new[] { new MemoryGenerationPurge(0, Now.AddMinutes(1)), new MemoryGenerationPurge(2, Now.AddMinutes(9)) };
        await store.UpsertAsync(State(withPurges) with { PendingPurges = purges }, ct);
        await store.UpsertAsync(State(without), ct);

        var read = (await store.GetAsync(withPurges, ct))!;
        var listed = (await store.ListWithPendingPurgesAsync(ct)).Select(state => state.TenantId).ToList();

        Assert.Equal(purges, read.PendingPurges);
        Assert.Contains(withPurges, listed);
        Assert.DoesNotContain(without, listed);

        Assert.True(await store.TryReplaceAsync(read with { PendingPurges = null, UpdatedAt = Now.AddMinutes(2) }, read.UpdatedAt, ct));
        Assert.DoesNotContain(withPurges, (await store.ListWithPendingPurgesAsync(ct)).Select(state => state.TenantId));
        Assert.Null((await store.GetAsync(withPurges, ct))!.PendingPurges);
    }

    /// <summary>Claims until the tenant's own run comes back (other runs left in a shared database may be served first); null when it never does.</summary>
    private static async Task<MemoryEmbeddingState?> ClaimForAsync(
        IMemoryEmbeddingStateStore store, string tenant, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 200; i++)
        {
            var claimed = await store.ClaimRunAsync(now, leaseUntil, cancellationToken);
            if (claimed is null)
            {
                return null;
            }

            if (string.Equals(claimed.TenantId.Trim(), tenant, StringComparison.OrdinalIgnoreCase))
            {
                return claimed;
            }
        }

        return null;
    }

    private IMemoryEmbeddingStateStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
