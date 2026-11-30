using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Identity;

/// <summary>
/// Behavioral contract every <see cref="ILoginAttemptStore"/> must satisfy: a counter round trips and can be reset, an idle
/// entry expires after the entry lifetime, and a lockout keeps its entry until the lockout ends. Adapters take the clock and
/// the lifetime so expiry is tested without waiting; every test uses its own keys, so adapters that share infrastructure
/// across tests stay isolated.
/// </summary>
public abstract class LoginAttemptStoreContractTests : IAsyncLifetime
{
    /// <summary>The entry lifetime every <see cref="CreateStoreAsync"/> call is asked for.</summary>
    protected static readonly TimeSpan EntryLifetime = TimeSpan.FromMinutes(15);

    private ManualClock _clock = new(DateTimeOffset.UtcNow);
    private ILoginAttemptStore? _store;

    /// <summary>Creates the store over <paramref name="clock"/> with <paramref name="entryLifetime"/>; null when the backend is unavailable.</summary>
    protected abstract Task<ILoginAttemptStore?> CreateStoreAsync(TimeProvider clock, TimeSpan entryLifetime);

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync()
    {
        _clock = new ManualClock(DateTimeOffset.UtcNow);
        _store = await CreateStoreAsync(_clock, EntryLifetime);
    }

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task UnknownKey_ReturnsNull()
    {
        var store = RequireStore();

        Assert.Null(await store.GetAsync(NewKey(), Ct));
    }

    [Fact]
    public async Task Set_ThenGet_ReturnsTheState()
    {
        var store = RequireStore();
        var key = NewKey();
        var lockedUntil = _clock.GetUtcNow().AddMinutes(10);

        await store.SetAsync(key, new LoginAttemptState(3, lockedUntil), Ct);
        var loaded = await store.GetAsync(key, Ct);

        Assert.NotNull(loaded);
        Assert.Equal(3, loaded.FailureCount);
        Assert.Equal(lockedUntil.ToUnixTimeMilliseconds(), loaded.LockedUntil!.Value.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task Set_OverwritesAndKeysAreIndependent()
    {
        var store = RequireStore();
        var key = NewKey();
        var other = NewKey();

        await store.SetAsync(key, new LoginAttemptState(1, null), Ct);
        await store.SetAsync(key, new LoginAttemptState(2, null), Ct);
        await store.SetAsync(other, new LoginAttemptState(9, null), Ct);

        Assert.Equal(2, (await store.GetAsync(key, Ct))!.FailureCount);
        Assert.Null((await store.GetAsync(key, Ct))!.LockedUntil);
        Assert.Equal(9, (await store.GetAsync(other, Ct))!.FailureCount);
    }

    [Fact]
    public async Task Reset_RemovesIt()
    {
        var store = RequireStore();
        var key = NewKey();
        await store.SetAsync(key, new LoginAttemptState(2, null), Ct);

        await store.ResetAsync(key, Ct);
        await store.ResetAsync(NewKey(), Ct);

        Assert.Null(await store.GetAsync(key, Ct));
    }

    [Fact]
    public async Task EntryExpiresAfterTheLifetimeWhenNotLocked()
    {
        var store = RequireStore();
        var key = NewKey();
        await store.SetAsync(key, new LoginAttemptState(1, null), Ct);

        _clock.Advance(EntryLifetime - TimeSpan.FromMinutes(1));
        Assert.NotNull(await store.GetAsync(key, Ct));

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(await store.GetAsync(key, Ct));
    }

    [Fact]
    public async Task LockoutOutlivesTheEntryLifetime()
    {
        var store = RequireStore();
        var key = NewKey();
        await store.SetAsync(key, new LoginAttemptState(5, _clock.GetUtcNow().AddHours(1)), Ct);

        _clock.Advance(EntryLifetime + TimeSpan.FromMinutes(1));
        Assert.Equal(5, (await store.GetAsync(key, Ct))!.FailureCount);

        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Null(await store.GetAsync(key, Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ILoginAttemptStore RequireStore()
    {
        Assert.SkipWhen(_store is null, "The backing infrastructure for this login attempt store is not available.");
        return _store!;
    }

    private static string NewKey() => $"default:{Guid.NewGuid():N}@example.test";

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
