using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Storage.Infrastructure;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IUserMediaRecordStore"/> adapter must satisfy: owner-scoped reads and writes (a wrong tenant or
/// owner finds nothing), usage counting, the due list in (expiry, id) order with a cursor, tombstone listing, and the sweeper lease.
/// Each test uses fresh random tenant ids so adapters that share infrastructure across tests stay isolated.
/// </summary>
public abstract class UserMediaRecordStoreContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Created = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    private IUserMediaRecordStore? _store;

    protected abstract Task<IUserMediaRecordStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static UserMediaRecord Record(string tenant, string owner, DateTimeOffset? expires = null, UserMediaState state = UserMediaState.Available, long size = 10, DateTimeOffset? created = null, string? id = null)
        => new(id ?? NewId(), tenant, owner, "user-media/a/b/" + NewId(), "image/png", size, new string('a', 64), "chat-upload",
            created ?? Created, expires ?? Created.AddDays(7), state, "session-1", "job-1");

    [Fact]
    public async Task Insert_ThenGet_RoundTripsEveryField()
    {
        var store = RequireStore();
        var record = Record(NewId(), "alice");

        await store.InsertAsync(record, Ct);
        var loaded = await store.GetAsync(record.TenantId, "alice", record.MediaId, Ct);

        Assert.Equal(record, loaded);
    }

    [Fact]
    public async Task ListByCorrelation_ReturnsOnlyThatOwnersRecordsOfTheCorrelation_NewestFirst()
    {
        var store = RequireStore();
        var tenant = NewId();
        var older = Record(tenant, "alice") with { CorrelationId = "job-a" };
        var newer = Record(tenant, "alice", state: UserMediaState.Deleted, created: Created.AddMinutes(1)) with { CorrelationId = "job-a" };
        await store.InsertAsync(older, Ct);
        await store.InsertAsync(newer, Ct);
        await store.InsertAsync(Record(tenant, "alice") with { CorrelationId = "job-b" }, Ct);
        await store.InsertAsync(Record(tenant, "alice") with { CorrelationId = "JOB-A" }, Ct);
        await store.InsertAsync(Record(tenant, "alice") with { CorrelationId = null }, Ct);
        await store.InsertAsync(Record(tenant, "bob") with { CorrelationId = "job-a" }, Ct);
        await store.InsertAsync(Record(NewId(), "alice") with { CorrelationId = "job-a" }, Ct);

        var found = await store.ListByCorrelationAsync(tenant, "alice", "job-a", Ct);

        Assert.Equal([newer, older], found);
        Assert.Empty(await store.ListByCorrelationAsync(tenant, "alice", "job-c", Ct));
    }

    [Fact]
    public async Task Insert_OfAnExistingId_Throws()
    {
        var store = RequireStore();
        var record = Record(NewId(), "alice");
        await store.InsertAsync(record, Ct);

        await Assert.ThrowsAnyAsync<Exception>(async () => await store.InsertAsync(record, Ct));
    }

    [Fact]
    public async Task OwnerScoping_AWrongTenantOrOwner_FindsNothing_AndChangesNothing()
    {
        var store = RequireStore();
        var tenant = NewId();
        var record = Record(tenant, "alice");
        await store.InsertAsync(record, Ct);

        Assert.Null(await store.GetAsync(tenant, "bob", record.MediaId, Ct));
        Assert.Null(await store.GetAsync(NewId(), "alice", record.MediaId, Ct));
        Assert.Null(await store.GetAsync(tenant, "Alice", record.MediaId, Ct));
        Assert.False(await store.ReplaceAsync(record with { OwnerUserId = "bob" }, Ct));
        Assert.False(await store.RemoveAsync(tenant, "bob", record.MediaId, Ct));
        Assert.Empty(await store.ListByOwnerAsync(tenant, "bob", Ct));
        Assert.Equal(record, await store.GetAsync(tenant, "alice", record.MediaId, Ct));
    }

    [Fact]
    public async Task ReplaceIfState_WritesOnlyWhileTheStoredStateIsTheExpectedOne()
    {
        var store = RequireStore();
        var record = Record(NewId(), "alice");
        await store.InsertAsync(record, Ct);
        var deleted = record with { State = UserMediaState.Deleted };
        var expired = record with { State = UserMediaState.Expired };

        Assert.True(await store.ReplaceIfStateAsync(deleted, UserMediaState.Available, Ct));
        Assert.False(await store.ReplaceIfStateAsync(expired, UserMediaState.Available, Ct));
        Assert.Equal(UserMediaState.Deleted, (await store.GetAsync(record.TenantId, "alice", record.MediaId, Ct))!.State);
        Assert.False(await store.ReplaceIfStateAsync(expired with { MediaId = NewId() }, UserMediaState.Available, Ct));
    }

    [Fact]
    public async Task Replace_ThenRemove()
    {
        var store = RequireStore();
        var record = Record(NewId(), "alice");
        await store.InsertAsync(record, Ct);

        var changed = record with { State = UserMediaState.Expired };
        Assert.True(await store.ReplaceAsync(changed, Ct));
        Assert.Equal(UserMediaState.Expired, (await store.GetAsync(record.TenantId, "alice", record.MediaId, Ct))!.State);
        Assert.True(await store.RemoveAsync(record.TenantId, "alice", record.MediaId, Ct));
        Assert.False(await store.RemoveAsync(record.TenantId, "alice", record.MediaId, Ct));
        Assert.Null(await store.GetAsync(record.TenantId, "alice", record.MediaId, Ct));
    }

    [Fact]
    public async Task ListByOwner_IsNewestFirst_AndOnlyTheOwners()
    {
        var store = RequireStore();
        var tenant = NewId();
        var older = Record(tenant, "alice", created: Created);
        var newer = Record(tenant, "alice", created: Created.AddMinutes(5));
        await store.InsertAsync(older, Ct);
        await store.InsertAsync(newer, Ct);
        await store.InsertAsync(Record(tenant, "bob"), Ct);

        var list = await store.ListByOwnerAsync(tenant, "alice", Ct);

        Assert.Equal([newer.MediaId, older.MediaId], list.Select(r => r.MediaId));
    }

    [Fact]
    public async Task Usage_CountsOnlyAvailableUnexpiredRecordsOfTheOwner()
    {
        var store = RequireStore();
        var tenant = NewId();
        await store.InsertAsync(Record(tenant, "alice", size: 100), Ct);
        await store.InsertAsync(Record(tenant, "alice", size: 50), Ct);
        await store.InsertAsync(Record(tenant, "alice", size: 7, expires: Created.AddDays(1)), Ct);
        await store.InsertAsync(Record(tenant, "alice", size: 7, state: UserMediaState.Expired), Ct);
        await store.InsertAsync(Record(tenant, "alice", size: 7, state: UserMediaState.Deleted), Ct);
        await store.InsertAsync(Record(tenant, "bob", size: 1000), Ct);

        Assert.Equal(new UserMediaUsage(3, 157), await store.GetUsageAsync(tenant, "alice", Created.AddHours(1), Ct));
        Assert.Equal(new UserMediaUsage(2, 150), await store.GetUsageAsync(tenant, "alice", Created.AddDays(1), Ct));
        Assert.Equal(new UserMediaUsage(0, 0), await store.GetUsageAsync(tenant, "carol", Created, Ct));
    }

    [Fact]
    public async Task ListDue_OrdersByExpiryThenId_PagesWithTheCursor_AndSkipsTheNotDue()
    {
        var store = RequireStore();
        var tenant = NewId();
        var late = Record(tenant, "alice", expires: Created.AddDays(2));
        var tieA = Record(tenant, "alice", expires: Created.AddDays(1), id: "00000000000000000000000000000a01");
        var tieB = Record(tenant, "bob", expires: Created.AddDays(1), id: "00000000000000000000000000000a02");
        var early = Record(tenant, "alice", expires: Created.AddHours(1));
        var notDue = Record(tenant, "alice", expires: Created.AddDays(30));
        var expiredAlready = Record(tenant, "alice", expires: Created.AddHours(2), state: UserMediaState.Expired);
        foreach (var record in new[] { late, tieB, notDue, early, tieA, expiredAlready })
        {
            await store.InsertAsync(record, Ct);
        }

        var now = Created.AddDays(3);
        var first = Mine(await store.ListDueAsync(now, 100, null, Ct), tenant);
        Assert.Equal([early.MediaId, tieA.MediaId, tieB.MediaId, late.MediaId], first.Select(r => r.MediaId));

        // The pages are cut over a store that may hold other tests' rows: walk with the cursor and keep this tenant's.
        var seen = new List<UserMediaRecord>();
        UserMediaDueCursor? cursor = null;
        while (true)
        {
            var page = await store.ListDueAsync(now, 2, cursor, Ct);
            if (page.Count == 0)
            {
                break;
            }

            seen.AddRange(Mine(page, tenant));
            cursor = new UserMediaDueCursor(page[^1].ExpiresAt, page[^1].MediaId);
        }

        Assert.Equal(first.Select(r => r.MediaId), seen.Select(r => r.MediaId));
    }

    [Fact]
    public async Task ListTombstones_ReturnsOnlyNonAvailableRecordsAtOrBeforeTheCutoff()
    {
        var store = RequireStore();
        var tenant = NewId();
        var oldExpired = Record(tenant, "alice", state: UserMediaState.Expired, expires: Created);
        var oldDeleted = Record(tenant, "alice", state: UserMediaState.Deleted, expires: Created.AddDays(1));
        var young = Record(tenant, "alice", state: UserMediaState.Expired, expires: Created.AddDays(20));
        var available = Record(tenant, "alice", expires: Created);
        foreach (var record in new[] { oldExpired, oldDeleted, young, available })
        {
            await store.InsertAsync(record, Ct);
        }

        var found = Mine(await store.ListTombstonesAsync(Created.AddDays(10), 1000, Ct), tenant);

        Assert.Equal([oldExpired.MediaId, oldDeleted.MediaId], found.Select(r => r.MediaId));
    }

    [Fact]
    public async Task Lease_IsExclusive_RenewableByTheHolder_AndTakenOverWhenExpired()
    {
        var store = RequireStore();
        var name = "lease-" + NewId();
        var now = Created;

        Assert.True(await store.TryAcquireLeaseAsync(name, "a", now, TimeSpan.FromMinutes(5), Ct));
        Assert.False(await store.TryAcquireLeaseAsync(name, "b", now.AddMinutes(1), TimeSpan.FromMinutes(5), Ct));
        Assert.True(await store.TryAcquireLeaseAsync(name, "a", now.AddMinutes(2), TimeSpan.FromMinutes(5), Ct));
        Assert.False(await store.TryAcquireLeaseAsync(name, "b", now.AddMinutes(6), TimeSpan.FromMinutes(5), Ct));
        Assert.True(await store.TryAcquireLeaseAsync(name, "b", now.AddMinutes(8), TimeSpan.FromMinutes(5), Ct));
        Assert.False(await store.TryAcquireLeaseAsync(name, "a", now.AddMinutes(9), TimeSpan.FromMinutes(5), Ct));
    }

    [Fact]
    public async Task ReleaseLease_FreesItForOthers_ButOnlyForTheHolder()
    {
        var store = RequireStore();
        var name = "lease-" + NewId();
        Assert.True(await store.TryAcquireLeaseAsync(name, "a", Created, TimeSpan.FromMinutes(5), Ct));

        await store.ReleaseLeaseAsync(name, "b", Ct);
        Assert.False(await store.TryAcquireLeaseAsync(name, "b", Created.AddMinutes(1), TimeSpan.FromMinutes(5), Ct));

        await store.ReleaseLeaseAsync(name, "a", Ct);
        Assert.True(await store.TryAcquireLeaseAsync(name, "b", Created.AddMinutes(1), TimeSpan.FromMinutes(5), Ct));
    }

    [Fact]
    public async Task InsertWithinQuota_StoresWhileTheOwnerFits_AndRefusesTheLimitItBreaks()
    {
        var store = RequireStore();
        var tenant = NewId();
        var now = Created.AddHours(1);

        var first = await store.InsertWithinQuotaAsync(Record(tenant, "alice", size: 40), maxItems: 2, maxBytes: 100, now, Ct);
        var second = await store.InsertWithinQuotaAsync(Record(tenant, "alice", size: 40), maxItems: 2, maxBytes: 100, now, Ct);
        var third = await store.InsertWithinQuotaAsync(Record(tenant, "alice", size: 1), maxItems: 2, maxBytes: 100, now, Ct);

        Assert.True(first.Inserted);
        Assert.True(second.Inserted);
        Assert.Equal(("items", false, 2, 80L), (third.ExceededLimit, third.Inserted, third.CurrentItems, third.CurrentBytes));
        var bytes = await store.InsertWithinQuotaAsync(Record(tenant, "bob", size: 101), maxItems: 2, maxBytes: 100, now, Ct);
        Assert.Equal(("bytes", false), (bytes.ExceededLimit, bytes.Inserted));
        Assert.Equal(2, (await store.ListByOwnerAsync(tenant, "alice", Ct)).Count);
        Assert.Empty(await store.ListByOwnerAsync(tenant, "bob", Ct));
    }

    [Fact]
    public async Task InsertWithinQuota_DoesNotCountExpiredOrDeletedRecords_AndAnotherOwnerHasItsOwnRoom()
    {
        var store = RequireStore();
        var tenant = NewId();
        var now = Created.AddDays(10);
        await store.InsertAsync(Record(tenant, "alice", expires: Created.AddDays(7), size: 90), Ct);
        await store.InsertAsync(Record(tenant, "alice", expires: now.AddDays(1), state: UserMediaState.Deleted, size: 90), Ct);
        await store.InsertAsync(Record(tenant, "bob", expires: now.AddDays(1), size: 90), Ct);

        var result = await store.InsertWithinQuotaAsync(Record(tenant, "alice", expires: now.AddDays(1), size: 90), maxItems: 1, maxBytes: 100, now, Ct);

        Assert.True(result.Inserted);
        Assert.Equal((0, 0L), (result.CurrentItems, result.CurrentBytes));
    }

    [Fact]
    public async Task InsertWithinQuota_OfAnExistingId_Throws()
    {
        var store = RequireStore();
        var record = Record(NewId(), "alice");
        await store.InsertAsync(record, Ct);

        await Assert.ThrowsAnyAsync<Exception>(async () => await store.InsertWithinQuotaAsync(record, 10, 1000, Created, Ct));
    }

    [Fact]
    public async Task InsertWithinQuota_ParallelInsertsOfOneOwner_NeverPassTheLimit()
    {
        var store = RequireStore();
        var tenant = NewId();
        var now = Created.AddHours(1);

        var results = await Task.WhenAll(Enumerable.Range(0, 24)
            .Select(_ => Task.Run(async () => await store.InsertWithinQuotaAsync(Record(tenant, "alice", size: 10), maxItems: 5, maxBytes: 1_000, now, Ct), Ct)));

        Assert.Equal(5, results.Count(result => result.Inserted));
        Assert.All(results.Where(result => !result.Inserted), result => Assert.Equal("items", result.ExceededLimit));
        Assert.Equal(5, (await store.GetUsageAsync(tenant, "alice", now, Ct)).Items);
    }

    [Fact]
    public async Task InsertWithinQuota_ParallelInsertsOfOneOwner_NeverPassTheByteLimit()
    {
        var store = RequireStore();
        var tenant = NewId();
        var now = Created.AddHours(1);

        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(async () => await store.InsertWithinQuotaAsync(Record(tenant, "alice", size: 30), maxItems: 100, maxBytes: 100, now, Ct), Ct)));

        Assert.Equal(3, results.Count(result => result.Inserted));
        Assert.Equal(90, (await store.GetUsageAsync(tenant, "alice", now, Ct)).Bytes);
    }

    private static IReadOnlyList<UserMediaRecord> Mine(IReadOnlyList<UserMediaRecord> records, string tenant)
        => records.Where(r => r.TenantId == tenant).ToArray();

    private IUserMediaRecordStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}

/// <summary>The contract on the in-memory index.</summary>
public sealed class InMemoryUserMediaRecordStoreContractTests : UserMediaRecordStoreContractTests
{
    protected override Task<IUserMediaRecordStore?> CreateStoreAsync()
        => Task.FromResult<IUserMediaRecordStore?>(new InMemoryUserMediaRecordStore());
}
