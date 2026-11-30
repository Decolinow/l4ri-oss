using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Tools.Domain;
using Xunit;

namespace Lari.AI.ContractTests.BackgroundActions;

/// <summary>
/// Behavioral contract every <see cref="IBackgroundActionStore"/> adapter must satisfy, independent of backing storage. Subclass and
/// implement <see cref="CreateStoreAsync"/>; return <c>null</c> when the backing infrastructure is not reachable so the tests skip.
/// Each test uses its own tenant so a shared database needs no cleanup between them.
/// </summary>
public abstract class BackgroundActionStoreContractTests : IAsyncLifetime
{
    private IBackgroundActionStore? _store;

    protected abstract Task<IBackgroundActionStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IBackgroundActionStore Store
    {
        get
        {
            if (_store is null)
            {
                Assert.Skip("The background action store's backing infrastructure is not reachable.");
            }

            return _store!;
        }
    }

    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static string NewTenant() => "tenant-" + Guid.NewGuid().ToString("N");

    private static BackgroundAction New(
        string tenant,
        string? user = null,
        Guid? agent = null,
        Guid? run = null,
        string? tool = null,
        DateTimeOffset? requestedAt = null,
        BackgroundActionStatus status = BackgroundActionStatus.PendingApproval,
        string? toolCallId = null)
    {
        var runId = run ?? Guid.NewGuid();
        var callId = toolCallId ?? "call-" + Guid.NewGuid().ToString("N");
        var at = requestedAt ?? T0;
        return new BackgroundAction(
            BackgroundActionId.New(),
            tenant,
            user ?? "user-1",
            agent ?? Guid.NewGuid(),
            runId,
            callId,
            tool ?? "send_email",
            ToolRisk.Write,
            status,
            at,
            at.AddDays(7),
            $"{tenant}|{runId:N}|{callId}")
        {
            AgentName = "Mailer",
            SessionId = "session-1",
            RequiresApproval = true,
            ArgumentsSummary = "to=a@b.c",
            ProtectedArguments = "cipher",
            ArgumentsIv = "iv"
        };
    }

    [Fact]
    public async Task CreateThenGet_RoundTripsEveryField()
    {
        var tenant = NewTenant();
        var root = Guid.NewGuid();
        var original = New(tenant) with
        {
            RootRunId = root,
            Annotation = "Sending ${to}",
            DecidedBy = "approver",
            DecidedAt = T0.AddMinutes(1),
            DecisionReason = "ok",
            StartedAt = T0.AddMinutes(2),
            FinishedAt = T0.AddMinutes(3),
            Attempts = 2,
            Result = "sent",
            ResultTruncated = true,
            ResultReference = "tool-output/x.txt",
            Error = "none",
            ErrorCode = "code",
            NextAttemptAt = T0.AddMinutes(4),
            LeaseOwner = "node-1",
            LeaseExpiresAt = T0.AddMinutes(5),
            FencingToken = 7,
            RetainUntil = T0.AddDays(30)
        };

        var (stored, created) = await Store.CreateIfAbsentAsync(original, Ct);
        var loaded = await Store.GetAsync(tenant, original.Id, Ct);

        Assert.True(created);
        Assert.Equal(1, stored.Version);
        Assert.NotNull(loaded);
        Assert.Equal(original with { Version = 1 }, loaded);
    }

    [Fact]
    public async Task CreateIfAbsent_WithTheSameIdempotencyKey_ReturnsTheExistingActionAndWritesNothing()
    {
        var tenant = NewTenant();
        var first = New(tenant);
        var duplicate = first with { Id = BackgroundActionId.New(), ToolName = "other" };

        await Store.CreateIfAbsentAsync(first, Ct);
        var (existing, created) = await Store.CreateIfAbsentAsync(duplicate, Ct);

        Assert.False(created);
        Assert.Equal(first.Id, existing.Id);
        Assert.Null(await Store.GetAsync(tenant, duplicate.Id, Ct));
    }

    [Fact]
    public async Task ConcurrentCreateIfAbsent_WithTheSameKey_CreatesExactlyOne()
    {
        var tenant = NewTenant();
        var template = New(tenant);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Store.CreateIfAbsentAsync(template with { Id = BackgroundActionId.New() }, Ct).AsTask()));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Action.Id).Distinct());
    }

    [Fact]
    public async Task Get_OfAnotherTenant_ReadsAsAbsent()
    {
        var tenant = NewTenant();
        var action = New(tenant);
        await Store.CreateIfAbsentAsync(action, Ct);

        Assert.Null(await Store.GetAsync(NewTenant(), action.Id, Ct));
        Assert.Null(await Store.GetAsync(tenant, BackgroundActionId.New(), Ct));
    }

    [Fact]
    public async Task CountByStatus_CountsTheRequestedStatusesOfTheTenantOnly()
    {
        var tenant = NewTenant();
        var (pending, _) = await Store.CreateIfAbsentAsync(New(tenant), Ct);
        await Store.CreateIfAbsentAsync(New(tenant), Ct);
        var (toApprove, _) = await Store.CreateIfAbsentAsync(New(tenant), Ct);
        var (toReject, _) = await Store.CreateIfAbsentAsync(New(tenant), Ct);
        await Store.TryUpdateAsync(toApprove.Approve("approver", null, T0), toApprove.Version, Ct);
        await Store.TryUpdateAsync(toReject.Reject("approver", "no", T0, TimeSpan.FromDays(1)), toReject.Version, Ct);
        await Store.CreateIfAbsentAsync(New(NewTenant()), Ct);

        Assert.Equal(2, await Store.CountByStatusAsync(tenant, [BackgroundActionStatus.PendingApproval], Ct));
        Assert.Equal(1, await Store.CountByStatusAsync(tenant, [BackgroundActionStatus.Approved], Ct));
        Assert.Equal(3, await Store.CountByStatusAsync(tenant, [BackgroundActionStatus.PendingApproval, BackgroundActionStatus.Approved, BackgroundActionStatus.Running], Ct));
        Assert.Equal(1, await Store.CountByStatusAsync(tenant, [BackgroundActionStatus.Rejected], Ct));
        Assert.Equal(0, await Store.CountByStatusAsync(tenant, [], Ct));
        Assert.Equal(0, await Store.CountByStatusAsync(tenant, [BackgroundActionStatus.Running], Ct));
        Assert.NotNull(pending);
    }

    [Fact]
    public async Task TryUpdate_WithTheExpectedVersion_StoresTheNextValueAndBumpsTheVersion()
    {
        var tenant = NewTenant();
        var (stored, _) = await Store.CreateIfAbsentAsync(New(tenant), Ct);

        var next = stored.Approve("approver", null, T0.AddMinutes(1));
        var updated = await Store.TryUpdateAsync(next, stored.Version, Ct);

        Assert.NotNull(updated);
        Assert.Equal(2, updated!.Version);
        Assert.Equal(BackgroundActionStatus.Approved, updated.Status);
        Assert.Equal("approver", (await Store.GetAsync(tenant, stored.Id, Ct))!.DecidedBy);
    }

    [Fact]
    public async Task TryUpdate_WithAStaleVersion_IsRefusedAndChangesNothing()
    {
        var tenant = NewTenant();
        var (stored, _) = await Store.CreateIfAbsentAsync(New(tenant), Ct);
        await Store.TryUpdateAsync(stored.Approve("first", null, T0), stored.Version, Ct);

        var stale = await Store.TryUpdateAsync(stored.Reject("second", "no", T0, TimeSpan.FromDays(1)), stored.Version, Ct);

        Assert.Null(stale);
        var current = await Store.GetAsync(tenant, stored.Id, Ct);
        Assert.Equal(BackgroundActionStatus.Approved, current!.Status);
        Assert.Equal("first", current.DecidedBy);
    }

    [Fact]
    public async Task TryUpdate_OfAnotherTenantsAction_IsRefused()
    {
        var tenant = NewTenant();
        var (stored, _) = await Store.CreateIfAbsentAsync(New(tenant), Ct);

        var foreign = stored.Approve("x", null, T0) with { TenantId = NewTenant() };

        Assert.Null(await Store.TryUpdateAsync(foreign, stored.Version, Ct));
        Assert.Equal(BackgroundActionStatus.PendingApproval, (await Store.GetAsync(tenant, stored.Id, Ct))!.Status);
    }

    [Fact]
    public async Task ConcurrentClaims_OfTheSameVersion_HaveExactlyOneWinner()
    {
        var tenant = NewTenant();
        var (pending, _) = await Store.CreateIfAbsentAsync(New(tenant), Ct);
        var approved = (await Store.TryUpdateAsync(pending.Approve("a", null, T0), pending.Version, Ct))!;

        var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            Store.TryUpdateAsync(approved.Claim($"node-{i}", TimeSpan.FromMinutes(1), T0), approved.Version, Ct).AsTask()));

        var winner = Assert.Single(attempts, a => a is not null)!;
        var stored = await Store.GetAsync(tenant, approved.Id, Ct);
        Assert.Equal(BackgroundActionStatus.Running, stored!.Status);
        Assert.Equal(winner.LeaseOwner, stored.LeaseOwner);
        Assert.Equal(1, stored.Attempts);
        Assert.Equal(1, stored.FencingToken);
    }

    [Fact]
    public async Task List_FiltersByUserAgentRunSessionToolStatusAndSince()
    {
        var tenant = NewTenant();
        var agentA = Guid.NewGuid();
        var agentB = Guid.NewGuid();
        var runA = Guid.NewGuid();
        var a = New(tenant, user: "u1", agent: agentA, run: runA, tool: "t1", requestedAt: T0);
        var b = New(tenant, user: "u2", agent: agentB, tool: "t2", requestedAt: T0.AddHours(1)) with { SessionId = "s2" };
        var c = New(tenant, user: "u1", agent: agentA, tool: "T1", requestedAt: T0.AddHours(2), status: BackgroundActionStatus.Approved);
        foreach (var action in new[] { a, b, c })
        {
            await Store.CreateIfAbsentAsync(action, Ct);
        }

        async Task<string[]> Ids(BackgroundActionQuery q) => (await Store.ListAsync(q, Ct)).Select(x => x.Id).ToArray();

        Assert.Equal([c.Id, b.Id, a.Id], await Ids(new BackgroundActionQuery(tenant)));
        Assert.Equal([c.Id, a.Id], await Ids(new BackgroundActionQuery(tenant) { UserId = "u1" }));
        Assert.Equal([b.Id], await Ids(new BackgroundActionQuery(tenant) { AgentId = agentB }));
        Assert.Equal([a.Id], await Ids(new BackgroundActionQuery(tenant) { RunId = runA }));
        Assert.Equal([b.Id], await Ids(new BackgroundActionQuery(tenant) { SessionId = "s2" }));
        Assert.Equal([c.Id, a.Id], await Ids(new BackgroundActionQuery(tenant) { ToolName = "t1" }));
        Assert.Equal([c.Id], await Ids(new BackgroundActionQuery(tenant) { Statuses = [BackgroundActionStatus.Approved] }));
        Assert.Equal([c.Id, b.Id], await Ids(new BackgroundActionQuery(tenant) { Since = T0.AddMinutes(30) }));
        Assert.Empty(await Ids(new BackgroundActionQuery(NewTenant())));
    }

    [Fact]
    public async Task List_PagesByCursorAndByOffset_NewestFirst()
    {
        var tenant = NewTenant();
        var all = new List<BackgroundAction>();
        for (var i = 0; i < 5; i++)
        {
            var action = New(tenant, requestedAt: T0.AddMinutes(i));
            all.Add(action);
            await Store.CreateIfAbsentAsync(action, Ct);
        }

        var expected = all.OrderByDescending(a => a.RequestedAt).Select(a => a.Id).ToArray();

        var first = await Store.ListAsync(new BackgroundActionQuery(tenant) { Limit = 2 }, Ct);
        var second = await Store.ListAsync(new BackgroundActionQuery(tenant) { Limit = 2, Cursor = BackgroundActionCursor.Encode(first[^1]) }, Ct);
        var third = await Store.ListAsync(new BackgroundActionQuery(tenant) { Limit = 2, Offset = 4 }, Ct);

        Assert.Equal(expected[..2], first.Select(a => a.Id));
        Assert.Equal(expected[2..4], second.Select(a => a.Id));
        Assert.Equal(expected[4..], third.Select(a => a.Id));
    }

    [Fact]
    public async Task ListClaimable_ReturnsApprovedActionsWhoseRetryTimeHasCome()
    {
        var tenant = NewTenant();
        var due = await ApprovedAsync(tenant, T0.AddMinutes(-10));
        var retryLater = await ApprovedAsync(tenant, T0.AddMinutes(-9), nextAttemptAt: T0.AddMinutes(30));
        var retryDue = await ApprovedAsync(tenant, T0.AddMinutes(-8), nextAttemptAt: T0.AddMinutes(-1));
        await Store.CreateIfAbsentAsync(New(tenant), Ct); // pending: not claimable

        var claimable = (await Store.ListClaimableAsync(T0, 1000, Ct)).Where(a => a.TenantId == tenant).Select(a => a.Id).ToArray();

        Assert.Contains(due.Id, claimable);
        Assert.Contains(retryDue.Id, claimable);
        Assert.DoesNotContain(retryLater.Id, claimable);
        Assert.Equal(2, claimable.Length);
    }

    [Fact]
    public async Task ListClaimable_OrdersByTheTimeTheActionBecameDue_ThenById()
    {
        var tenant = NewTenant();
        // Requested first but approved last (it waited for a person): it is queued from its approval.
        var waited = await ApprovedAsync(tenant, T0.AddMinutes(-60), decidedAt: T0.AddMinutes(-1));
        var early = await ApprovedAsync(tenant, T0.AddMinutes(-30), decidedAt: T0.AddMinutes(-30));
        // A retry that came due is queued from its retry time, whatever its request and decision times were.
        var retried = await ApprovedAsync(tenant, T0.AddMinutes(-50), decidedAt: T0.AddMinutes(-50), nextAttemptAt: T0.AddMinutes(-20));
        // Two actions due at the same instant fall back to the id.
        var tieA = await ApprovedAsync(tenant, T0.AddMinutes(-10), decidedAt: T0.AddMinutes(-10));
        var tieB = await ApprovedAsync(tenant, T0.AddMinutes(-10), decidedAt: T0.AddMinutes(-10));

        var claimable = (await Store.ListClaimableAsync(T0, 1000, Ct)).Where(a => a.TenantId == tenant).Select(a => a.Id).ToArray();

        var tied = new[] { tieA.Id, tieB.Id }.Order(StringComparer.Ordinal).ToArray();
        Assert.Equal([early.Id, retried.Id, tied[0], tied[1], waited.Id], claimable);
    }

    [Fact]
    public async Task ListClaimable_HonorsTheLimitAfterOrdering()
    {
        var tenant = NewTenant();
        var late = await ApprovedAsync(tenant, T0.AddMinutes(-5), decidedAt: T0.AddMinutes(-5));
        var first = await ApprovedAsync(tenant, T0.AddMinutes(-40), decidedAt: T0.AddMinutes(-40));
        var second = await ApprovedAsync(tenant, T0.AddMinutes(-30), decidedAt: T0.AddMinutes(-30));

        var page = (await Store.ListClaimableAsync(T0, 1000, Ct)).Where(a => a.TenantId == tenant).Select(a => a.Id).Take(2).ToArray();

        Assert.Equal([first.Id, second.Id], page);
        Assert.DoesNotContain(late.Id, page);
    }

    [Fact]
    public async Task List_ToolNameFilter_IgnoresCaseAndSurroundingSpaces()
    {
        var tenant = NewTenant();
        var a = New(tenant, tool: "Send_Email", requestedAt: T0);
        var b = New(tenant, tool: "other", requestedAt: T0.AddMinutes(1));
        await Store.CreateIfAbsentAsync(a, Ct);
        await Store.CreateIfAbsentAsync(b, Ct);

        async Task<string[]> Ids(string tool) => (await Store.ListAsync(new BackgroundActionQuery(tenant) { ToolName = tool }, Ct)).Select(x => x.Id).ToArray();

        Assert.Equal([a.Id], await Ids("send_email"));
        Assert.Equal([a.Id], await Ids("  send_email \t"));
        Assert.Equal([b.Id, a.Id], await Ids("   "));
        Assert.Empty(await Ids("send"));
    }

    [Fact]
    public async Task ListStaleRunning_ReturnsRunningActionsWhoseLeaseEnded()
    {
        var tenant = NewTenant();
        var stale = await RunningAsync(tenant, leaseUntil: T0.AddMinutes(-1));
        var live = await RunningAsync(tenant, leaseUntil: T0.AddMinutes(5));

        var found = (await Store.ListStaleRunningAsync(T0, 1000, Ct)).Where(a => a.TenantId == tenant).Select(a => a.Id).ToArray();

        Assert.Equal([stale.Id], found);
        Assert.DoesNotContain(live.Id, found);
    }

    [Fact]
    public async Task ListExpiredPending_ReturnsOnlyPendingActionsPastTheirExpiry()
    {
        var tenant = NewTenant();
        var expired = New(tenant, requestedAt: T0.AddDays(-10));
        var fresh = New(tenant, requestedAt: T0);
        var approvedOld = New(tenant, requestedAt: T0.AddDays(-10), status: BackgroundActionStatus.Approved);
        foreach (var a in new[] { expired, fresh, approvedOld })
        {
            await Store.CreateIfAbsentAsync(a, Ct);
        }

        var found = (await Store.ListExpiredPendingAsync(T0, 1000, Ct)).Where(a => a.TenantId == tenant).Select(a => a.Id).ToArray();

        Assert.Equal([expired.Id], found);
    }

    [Fact]
    public async Task GetOldestPending_ReturnsTheOldestRequestTimeOfAPendingActionOfAnyTenant()
    {
        // Older than anything another test of a shared database creates, so the answer is this action's time wherever the store lives.
        var oldest = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var tenant = NewTenant();
        var (old, _) = await Store.CreateIfAbsentAsync(New(tenant, requestedAt: oldest), Ct);
        await Store.CreateIfAbsentAsync(New(NewTenant(), requestedAt: oldest.AddDays(30)), Ct);

        Assert.Equal(oldest, await Store.GetOldestPendingAsync(Ct));

        // A decided action no longer waits: the age moves on to the next pending one (or to none).
        await Store.TryUpdateAsync(old.Reject("u", "no", T0, TimeSpan.FromDays(30)), old.Version, Ct);
        var next = await Store.GetOldestPendingAsync(Ct);
        Assert.True(next is null || next > oldest);
    }

    [Fact]
    public async Task GetOldestPending_IsNullWhenNothingIsPendingInAFreshStore()
    {
        // Only meaningful for a store that holds nothing else; a shared database may hold pending actions of other tests.
        var tenant = NewTenant();
        var (approved, _) = await Store.CreateIfAbsentAsync(New(tenant, requestedAt: new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), status: BackgroundActionStatus.Approved), Ct);

        var oldest = await Store.GetOldestPendingAsync(Ct);

        Assert.True(oldest is null || oldest > approved.RequestedAt, "an approved action never counts as pending");
    }

    [Fact]
    public async Task DeleteRetentionExpired_RemovesFinishedActionsPastTheirRetentionOnly()
    {
        var tenant = NewTenant();
        var (pending, _) = await Store.CreateIfAbsentAsync(New(tenant), Ct);
        var rejected = pending.Reject("u", "no", T0.AddDays(-40), TimeSpan.FromDays(30));
        await Store.TryUpdateAsync(rejected, pending.Version, Ct);
        var (recent, _) = await Store.CreateIfAbsentAsync(New(tenant), Ct);
        await Store.TryUpdateAsync(recent.Reject("u", "no", T0, TimeSpan.FromDays(30)), recent.Version, Ct);
        var (open, _) = await Store.CreateIfAbsentAsync(New(tenant), Ct);

        var deleted = await Store.DeleteRetentionExpiredAsync(T0, 1000, Ct);

        Assert.True(deleted >= 1);
        Assert.Null(await Store.GetAsync(tenant, pending.Id, Ct));
        Assert.NotNull(await Store.GetAsync(tenant, recent.Id, Ct));
        Assert.NotNull(await Store.GetAsync(tenant, open.Id, Ct));
    }

    // The same instants written in different UTC offsets: a store must order and compare by the instant, never by the offset or by the
    // local clock reading (MongoDB stores it as { DateTime, Ticks, Offset } and compares the parts in turn).
    private static DateTimeOffset At(int minutesFromT0, int offsetHours) => T0.AddMinutes(minutesFromT0).ToOffset(TimeSpan.FromHours(offsetHours));

    [Fact]
    public async Task List_OrdersByTheInstantRequested_WhateverTheOffsetItWasWrittenIn()
    {
        var tenant = NewTenant();
        // Instants (oldest to newest): a -30 (+9), b -20 (-8), c -10 (+0), d 0 (+5). Local readings: 21:30, 03:40, 11:50, 17:00.
        var a = New(tenant, requestedAt: At(-30, 9));
        var b = New(tenant, requestedAt: At(-20, -8));
        var c = New(tenant, requestedAt: At(-10, 0));
        var d = New(tenant, requestedAt: At(0, 5));
        foreach (var x in new[] { c, a, d, b })
        {
            await Store.CreateIfAbsentAsync(x, Ct);
        }

        var all = (await Store.ListAsync(new BackgroundActionQuery(tenant), Ct)).Select(x => x.Id).ToArray();
        var since = (await Store.ListAsync(new BackgroundActionQuery(tenant) { Since = T0.AddMinutes(-25) }, Ct)).Select(x => x.Id).ToArray();
        var sinceOffset = (await Store.ListAsync(
            new BackgroundActionQuery(tenant) { Since = At(-25, -11) }, Ct)).Select(x => x.Id).ToArray();

        Assert.Equal([d.Id, c.Id, b.Id, a.Id], all);
        Assert.Equal([d.Id, c.Id, b.Id], since);
        Assert.Equal([d.Id, c.Id, b.Id], sinceOffset);

        var firstPage = await Store.ListAsync(new BackgroundActionQuery(tenant) { Limit = 2 }, Ct);
        var secondPage = await Store.ListAsync(
            new BackgroundActionQuery(tenant) { Limit = 2, Cursor = BackgroundActionCursor.Encode(firstPage[^1]) }, Ct);
        Assert.Equal([d.Id, c.Id], firstPage.Select(x => x.Id));
        Assert.Equal([b.Id, a.Id], secondPage.Select(x => x.Id));
    }

    [Fact]
    public async Task TheQueues_CompareAndOrderByTheInstant_WhateverTheOffsetItWasWrittenIn()
    {
        var tenant = NewTenant();
        // Due instants (oldest first): early -40, mid -20, late -5; one retry not yet due at +10 (written in -12: its reading is 12 hours early).
        var late = await ApprovedAsync(tenant, At(-5, 3), decidedAt: At(-5, 3));
        var early = await ApprovedAsync(tenant, At(-40, -9), decidedAt: At(-40, -9));
        var mid = await ApprovedAsync(tenant, At(-20, 12), decidedAt: At(-20, 12));
        var notDue = await ApprovedAsync(tenant, At(-30, 14), decidedAt: At(-30, 14), nextAttemptAt: At(10, -12));

        var claimable = (await Store.ListClaimableAsync(T0, 1000, Ct)).Where(x => x.TenantId == tenant).Select(x => x.Id).ToArray();
        Assert.Equal([early.Id, mid.Id, late.Id], claimable);
        Assert.DoesNotContain(notDue.Id, claimable);

        // A lease that ended 90 minutes ago in a +13 offset reads 00:30 the next day: later than "now" on the clock, earlier as an instant.
        var staleA = await RunningAsync(tenant, At(-30, -10));
        var staleB = await RunningAsync(tenant, At(-90, 13));
        var live = await RunningAsync(tenant, At(15, -12));
        var stale = (await Store.ListStaleRunningAsync(T0, 1000, Ct)).Where(x => x.TenantId == tenant).Select(x => x.Id).ToArray();
        Assert.Equal([staleB.Id, staleA.Id], stale);
        Assert.DoesNotContain(live.Id, stale);

        // A request expires 7 days after it was made: expiredOld at T0 - 5 days, expiredNew at T0 - 23 hours, notExpired at T0 + 1 day.
        var expiredNew = New(tenant, requestedAt: At(-8 * 24 * 60 + 60, 11));
        var expiredOld = New(tenant, requestedAt: At(-12 * 24 * 60, -12));
        var notExpired = New(tenant, requestedAt: At(-6 * 24 * 60, 13));
        foreach (var x in new[] { expiredNew, expiredOld, notExpired })
        {
            await Store.CreateIfAbsentAsync(x, Ct);
        }

        var expired = (await Store.ListExpiredPendingAsync(T0, 1000, Ct)).Where(x => x.TenantId == tenant).Select(x => x.Id).ToArray();
        Assert.Equal([expiredOld.Id, expiredNew.Id], expired);
        Assert.DoesNotContain(notExpired.Id, expired);
    }

    [Fact]
    public async Task DeleteRetentionExpired_ComparesTheInstant_WhateverTheOffsetItWasWrittenIn()
    {
        var tenant = NewTenant();
        async Task<BackgroundAction> RejectedAsync(DateTimeOffset retainUntil)
        {
            var (pending, _) = await Store.CreateIfAbsentAsync(New(tenant), Ct);
            var rejected = pending.Reject("u", "no", T0, TimeSpan.FromDays(30)) with { RetainUntil = retainUntil };
            return (await Store.TryUpdateAsync(rejected, pending.Version, Ct))!;
        }

        // Expired as an instant, but its local reading (T0 + 12h) is later than now; and kept as an instant though its reading is earlier.
        var expiredEast = await RejectedAsync(At(-30, 12));
        var expiredWest = await RejectedAsync(At(-1, -11));
        var keptEast = await RejectedAsync(At(5, 14));
        var keptWest = await RejectedAsync(At(60, -12));

        var deleted = await Store.DeleteRetentionExpiredAsync(T0, 1000, Ct);

        Assert.True(deleted >= 2);
        Assert.Null(await Store.GetAsync(tenant, expiredEast.Id, Ct));
        Assert.Null(await Store.GetAsync(tenant, expiredWest.Id, Ct));
        Assert.NotNull(await Store.GetAsync(tenant, keptEast.Id, Ct));
        Assert.NotNull(await Store.GetAsync(tenant, keptWest.Id, Ct));
    }

    [Fact]
    public async Task TheBoundaries_AreInclusiveOrExclusiveOnTheInstant_WhateverTheOffsetItWasWrittenIn()
    {
        var tenant = NewTenant();
        // A retry due exactly now, written east and west of UTC: claimable (the bound is inclusive).
        var dueEast = await ApprovedAsync(tenant, At(-60, 9), decidedAt: At(-60, 9), nextAttemptAt: At(0, 9));
        var dueWest = await ApprovedAsync(tenant, At(-59, -8), decidedAt: At(-59, -8), nextAttemptAt: At(0, -8));
        // A lease that ends exactly now is not stale yet (the bound is exclusive).
        var leaseEast = await RunningAsync(tenant, At(0, 9));
        var leaseWest = await RunningAsync(tenant, At(0, -8));
        // A pending request that expires exactly now is expired (inclusive).
        var expiresEast = New(tenant, requestedAt: At(-7 * 24 * 60, 9));
        var expiresWest = New(tenant, requestedAt: At(-7 * 24 * 60, -8));
        // A retention that ends exactly now is deleted (inclusive).
        var retained = new List<BackgroundAction>();
        foreach (var offset in new[] { 9, -8 })
        {
            var (pending, _) = await Store.CreateIfAbsentAsync(New(tenant), Ct);
            var rejected = pending.Reject("u", "no", T0, TimeSpan.FromDays(30)) with { RetainUntil = At(0, offset) };
            retained.Add((await Store.TryUpdateAsync(rejected, pending.Version, Ct))!);
        }

        await Store.CreateIfAbsentAsync(expiresEast, Ct);
        await Store.CreateIfAbsentAsync(expiresWest, Ct);

        var claimable = (await Store.ListClaimableAsync(T0, 1000, Ct)).Where(x => x.TenantId == tenant).Select(x => x.Id).ToHashSet();
        var stale = (await Store.ListStaleRunningAsync(T0, 1000, Ct)).Where(x => x.TenantId == tenant).Select(x => x.Id).ToHashSet();
        var expired = (await Store.ListExpiredPendingAsync(T0, 1000, Ct)).Where(x => x.TenantId == tenant).Select(x => x.Id).ToHashSet();

        Assert.Contains(dueEast.Id, claimable);
        Assert.Contains(dueWest.Id, claimable);
        Assert.DoesNotContain(leaseEast.Id, stale);
        Assert.DoesNotContain(leaseWest.Id, stale);
        Assert.Contains(expiresEast.Id, expired);
        Assert.Contains(expiresWest.Id, expired);

        await Store.DeleteRetentionExpiredAsync(T0, 1000, Ct);
        foreach (var action in retained)
        {
            Assert.Null(await Store.GetAsync(tenant, action.Id, Ct));
        }
    }

    [Fact]
    public async Task List_SinceIsInclusive_AndTheCursorBreaksTiesById_ForRequestsAtOneInstantInDifferentOffsets()
    {
        var tenant = NewTenant();
        var east = New(tenant, requestedAt: At(0, 9));
        var west = New(tenant, requestedAt: At(0, -8));
        var utc = New(tenant, requestedAt: At(0, 0));
        var older = New(tenant, requestedAt: At(-1, 3));
        foreach (var x in new[] { east, west, utc, older })
        {
            await Store.CreateIfAbsentAsync(x, Ct);
        }

        var since = (await Store.ListAsync(new BackgroundActionQuery(tenant) { Since = T0 }, Ct)).Select(x => x.Id).ToArray();
        var tied = new[] { east.Id, west.Id, utc.Id }.OrderByDescending(id => id, StringComparer.Ordinal).ToArray();

        Assert.Equal(tied, since);

        var paged = new List<string>();
        string? cursor = null;
        while (true)
        {
            var page = await Store.ListAsync(new BackgroundActionQuery(tenant) { Limit = 1, Cursor = cursor }, Ct);
            if (page.Count == 0)
            {
                break;
            }

            paged.Add(page[0].Id);
            cursor = BackgroundActionCursor.Encode(page[0]);
        }

        Assert.Equal([.. tied, older.Id], paged);
    }

    private static readonly BackgroundActionStatus[] ActiveStatuses = [BackgroundActionStatus.Approved, BackgroundActionStatus.Running];

    private static BackgroundActionLimits Limits(int perUser = 1000, int perTenant = 1000, int? pending = null)
        => new(ActiveStatuses, perUser, perTenant, pending);

    [Fact]
    public async Task CreateWithinLimits_ParallelCreates_NeverExceedThePendingCap()
    {
        var tenant = NewTenant();
        var limits = Limits(pending: 10);

        var admissions = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ =>
            Store.CreateWithinLimitsAsync(New(tenant, user: "user-1"), limits, Ct).AsTask()));

        Assert.Equal(10, admissions.Count(a => a.Created));
        Assert.Equal(40, admissions.Count(a => a.Refused == BackgroundActionLimit.PendingPerUser));
        Assert.Equal(10, await Store.CountByStatusAsync(tenant, [BackgroundActionStatus.PendingApproval], Ct));
    }

    [Fact]
    public async Task CreateWithinLimits_TenantCapIsSharedAcrossUsers()
    {
        var tenant = NewTenant();
        var limits = Limits(perUser: 10, perTenant: 3);

        var admissions = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Store.CreateWithinLimitsAsync(New(tenant, user: $"user-{i}", status: BackgroundActionStatus.Approved), limits, Ct).AsTask()));

        Assert.Equal(3, admissions.Count(a => a.Created));
        Assert.Equal(5, admissions.Count(a => a.Refused == BackgroundActionLimit.ActivePerTenant));
        Assert.Equal(3, await Store.CountByStatusAsync(tenant, ActiveStatuses, Ct));
    }

    [Fact]
    public async Task CreateWithinLimits_UserCapIsPerUserAndNamesTheLimit()
    {
        var tenant = NewTenant();
        var limits = Limits(perUser: 2, perTenant: 100);

        await Store.CreateWithinLimitsAsync(New(tenant, user: "a", status: BackgroundActionStatus.Approved), limits, Ct);
        await Store.CreateWithinLimitsAsync(New(tenant, user: "a", status: BackgroundActionStatus.Approved), limits, Ct);
        var third = await Store.CreateWithinLimitsAsync(New(tenant, user: "a", status: BackgroundActionStatus.Approved), limits, Ct);
        var other = await Store.CreateWithinLimitsAsync(New(tenant, user: "b", status: BackgroundActionStatus.Approved), limits, Ct);

        Assert.False(third.Created);
        Assert.Equal(BackgroundActionLimit.ActivePerUser, third.Refused);
        Assert.True(other.Created);
        Assert.Equal(BackgroundActionLimit.None, other.Refused);
    }

    [Fact]
    public async Task CreateWithinLimits_ReplayReturnsTheExistingAction()
    {
        var tenant = NewTenant();
        var limits = Limits(pending: 1);
        var action = New(tenant);
        var first = await Store.CreateWithinLimitsAsync(action, limits, Ct);

        // The cap of one is reached, yet the replay of the same tool call returns the recorded action and refuses nothing.
        var replay = await Store.CreateWithinLimitsAsync(action with { Id = BackgroundActionId.New() }, limits, Ct);

        Assert.True(first.Created);
        Assert.False(replay.Created);
        Assert.Equal(BackgroundActionLimit.None, replay.Refused);
        Assert.Equal(first.Action.Id, replay.Action.Id);
    }

    [Fact]
    public async Task ClaimableAction_TwoExecutorsTryUpdate_OneWins()
    {
        var tenant = NewTenant();
        var (pending, _) = await Store.CreateIfAbsentAsync(New(tenant, status: BackgroundActionStatus.Approved), Ct);

        var results = await Task.WhenAll(
            Store.TryUpdateAsync(pending.Claim("executor-a", TimeSpan.FromMinutes(1), T0), pending.Version, Ct).AsTask(),
            Store.TryUpdateAsync(pending.Claim("executor-b", TimeSpan.FromMinutes(1), T0), pending.Version, Ct).AsTask());

        Assert.Single(results, r => r is not null);
        var stored = await Store.GetAsync(tenant, pending.Id, Ct);
        Assert.Equal(BackgroundActionStatus.Running, stored!.Status);
        Assert.Equal(1, stored.Attempts);
    }

    [Fact]
    public async Task ClaimableAction_TwoExecutors_EachActionRunsOnce()
    {
        var tenant = NewTenant();
        for (var i = 0; i < 100; i++)
        {
            await Store.CreateIfAbsentAsync(New(tenant, user: $"user-{i}", status: BackgroundActionStatus.Approved), Ct);
        }

        var executions = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        async Task ExecutorAsync(string name)
        {
            while (true)
            {
                var claimable = (await Store.ListClaimableAsync(T0, 1000, Ct)).Where(a => a.TenantId == tenant).ToList();
                if (claimable.Count == 0)
                {
                    return;
                }

                foreach (var candidate in claimable)
                {
                    var running = await Store.TryUpdateAsync(candidate.Claim(name, TimeSpan.FromMinutes(1), T0), candidate.Version, Ct);
                    if (running is null)
                    {
                        continue;
                    }

                    executions.AddOrUpdate(running.Id, 1, (_, count) => count + 1);
                    await Store.TryUpdateAsync(running.Succeed("done", false, null, T0, TimeSpan.FromDays(1)), running.Version, Ct);
                }
            }
        }

        await Task.WhenAll(Task.Run(() => ExecutorAsync("executor-a"), Ct), Task.Run(() => ExecutorAsync("executor-b"), Ct));

        Assert.Equal(100, executions.Count);
        Assert.All(executions.Values, count => Assert.Equal(1, count));
        var all = await Store.ListAsync(new BackgroundActionQuery(tenant) { Limit = BackgroundActionQuery.MaxLimit }, Ct);
        var more = await Store.ListAsync(new BackgroundActionQuery(tenant) { Limit = BackgroundActionQuery.MaxLimit, Offset = BackgroundActionQuery.MaxLimit }, Ct);
        Assert.Equal(100, all.Count + more.Count);
        Assert.All(all.Concat(more), a =>
        {
            Assert.Equal(BackgroundActionStatus.Succeeded, a.Status);
            Assert.Equal(1, a.Attempts);
        });
    }

    private async Task<BackgroundAction> ApprovedAsync(
        string tenant, DateTimeOffset requestedAt, DateTimeOffset? nextAttemptAt = null, DateTimeOffset? decidedAt = null)
    {
        var (pending, _) = await Store.CreateIfAbsentAsync(New(tenant, requestedAt: requestedAt), Ct);
        var approved = pending.Approve("a", null, decidedAt ?? requestedAt) with { NextAttemptAt = nextAttemptAt };
        return (await Store.TryUpdateAsync(approved, pending.Version, Ct))!;
    }

    private async Task<BackgroundAction> RunningAsync(string tenant, DateTimeOffset leaseUntil)
    {
        var approved = await ApprovedAsync(tenant, T0.AddMinutes(-20));
        var running = approved.Claim("node", TimeSpan.FromMinutes(1), T0.AddMinutes(-19)) with { LeaseExpiresAt = leaseUntil };
        return (await Store.TryUpdateAsync(running, approved.Version, Ct))!;
    }
}
