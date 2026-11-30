using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Agents;

/// <summary>Behavioral contract every <see cref="ICliSessionStore"/> adapter must satisfy.</summary>
public abstract class CliSessionStoreContractTests : IAsyncLifetime
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private ICliSessionStore? _store;
    protected ContractClock Clock { get; } = new();

    protected abstract Task<ICliSessionStore?> CreateStoreAsync(TimeProvider clock);
    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync(Clock);
    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private ICliSessionStore Store => _store ?? throw new Xunit.Sdk.XunitException("store unavailable");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ValueTask<CliSessionLease> Acquire(int history, string tenant = "t", string session = "s", string model = "m", string profileRevision = "1") =>
        Store.AcquireAsync(tenant, session, "profile", profileRevision, "conn", "1", model, history, Ttl, Lease, Ct);

    private async Task<CliSessionLease> StartAndCommit(int history, int committedCursor, string externalId = "ext-1")
    {
        var lease = await Acquire(history);
        await Store.CommitAsync(lease.Record.Id, externalId, committedCursor, Ttl, Ct);
        return lease;
    }

    [Fact]
    public async Task FirstAcquire_StartsANewPersistentSession()
    {
        if (_store is null) return;
        var lease = await Acquire(2);

        Assert.False(lease.Resuming);
        Assert.True(lease.Persistent);
        Assert.Empty(lease.Superseded);
        Assert.Null(lease.Record.ExternalId);
        Assert.Equal(2, lease.Record.Cursor);
    }

    [Fact]
    public async Task CommittedSession_IsResumedOnlyWhenTheTranscriptCursorMatches()
    {
        if (_store is null) return;
        var first = await StartAndCommit(history: 1, committedCursor: 3);

        var resumed = await Acquire(3);
        Assert.True(resumed.Resuming);
        Assert.True(resumed.Persistent);
        Assert.Equal(first.Record.Id, resumed.Record.Id);
        Assert.Equal("ext-1", resumed.Record.ExternalId);
        await Store.CommitAsync(resumed.Record.Id, "ext-1", 5, Ttl, Ct);

        var diverged = await Acquire(4);
        Assert.False(diverged.Resuming);
        Assert.Equal([first.Record.Id], diverged.Superseded);
        Assert.NotEqual(first.Record.Id, diverged.Record.Id);
    }

    [Theory]
    [InlineData("model")]
    [InlineData("revision")]
    public async Task ChangingTheRoute_SupersedesTheSession(string change)
    {
        if (_store is null) return;
        var first = await StartAndCommit(1, 2);

        var next = change == "model" ? await Acquire(2, model: "other") : await Acquire(2, profileRevision: "2");

        Assert.False(next.Resuming);
        Assert.Equal([first.Record.Id], next.Superseded);
    }

    [Fact]
    public async Task AHeldLease_MakesAConcurrentAttemptRunWithoutPersistence()
    {
        if (_store is null) return;
        await StartAndCommit(1, 2);
        var holder = await Acquire(2);
        Assert.True(holder.Resuming);

        var concurrent = await Acquire(2);
        Assert.False(concurrent.Persistent);
        Assert.False(concurrent.Resuming);
        Assert.Empty(concurrent.Superseded);

        await Store.CommitAsync(holder.Record.Id, "ext-1", 4, Ttl, Ct);
        Assert.True((await Acquire(4)).Resuming);
    }

    [Fact]
    public async Task ConcurrentAcquires_GiveExactlyOneAttemptTheLease()
    {
        if (_store is null) return;
        await StartAndCommit(1, 2);

        var leases = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(async () => await Acquire(2))));

        Assert.Equal(1, leases.Count(l => l.Persistent));
        Assert.Equal(1, leases.Count(l => l.Resuming));
    }

    [Fact]
    public async Task ConcurrentFirstAcquires_GiveExactlyOneAttemptAPersistentRecord()
    {
        if (_store is null) return;
        var leases = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(async () => await Acquire(0))));

        Assert.Equal(1, leases.Count(l => l.Persistent));
    }

    [Fact]
    public async Task AnExpiredLease_CanBeTakenOver_AndAnExpiredSessionIsNotResumed()
    {
        if (_store is null) return;
        var first = await StartAndCommit(1, 2);
        await Acquire(2);
        Clock.Advance(Lease + TimeSpan.FromSeconds(1));
        var takenOver = await Acquire(2);
        Assert.True(takenOver.Resuming);
        await Store.CommitAsync(takenOver.Record.Id, "ext-1", 2, Ttl, Ct);

        Clock.Advance(Ttl + TimeSpan.FromSeconds(1));
        var expired = await Acquire(2);

        Assert.False(expired.Resuming);
        Assert.Equal([first.Record.Id], expired.Superseded);
    }

    [Fact]
    public async Task RemoveExpired_DropsOnlyExpiredUnlockedRecords()
    {
        if (_store is null) return;
        var old = await StartAndCommit(1, 2);
        var keep = await Acquire(0, session: "keep");
        await Store.CommitAsync(keep.Record.Id, "ext-2", 1, TimeSpan.FromDays(2), Ct);
        // Expires in a second but is leased for five minutes: it must survive until the lease ends.
        var locked = await Store.AcquireAsync("t", "locked", "profile", "1", "conn", "1", "m", 0, TimeSpan.FromSeconds(1), Lease, Ct);
        await Store.CommitAsync(old.Record.Id, "ext-1", 2, TimeSpan.FromSeconds(1), Ct);
        Clock.Advance(TimeSpan.FromSeconds(2));

        var removed = await Store.RemoveExpiredAsync(Ct);

        Assert.Equal([old.Record.Id], removed);
        Assert.Empty(await Store.RemoveExpiredAsync(Ct));

        Clock.Advance(Lease);
        Assert.Equal([locked.Record.Id], await Store.RemoveExpiredAsync(Ct));
        Assert.True((await Acquire(1, session: "keep")).Resuming);
        Assert.Empty(await Store.RemoveExpiredAsync(Ct));
    }

    [Fact]
    public async Task DeleteSession_AndDiscard_RemoveTheRecordAndReportItsId()
    {
        if (_store is null) return;
        var first = await StartAndCommit(1, 2);
        Assert.Empty(await Store.DeleteSessionAsync("other-tenant", "s", Ct));
        Assert.Equal([first.Record.Id], await Store.DeleteSessionAsync("t", "s", Ct));
        Assert.Empty(await Store.DeleteSessionAsync("t", "s", Ct));
        Assert.False((await Acquire(2)).Resuming);

        var second = await Acquire(2, session: "other-session");
        Assert.Equal([second.Record.Id], await Store.DiscardAsync(second.Record.Id, Ct));
        Assert.Empty((await Acquire(2, session: "other-session")).Superseded);
    }

    [Fact]
    public async Task Sessions_AreIsolatedByTenantAndSessionKey()
    {
        if (_store is null) return;
        await StartAndCommit(1, 2);

        Assert.False((await Acquire(2, tenant: "other")).Resuming);
        Assert.False((await Acquire(2, session: "other")).Resuming);
        Assert.True((await Acquire(2)).Resuming);
    }
}
