using System.Collections.Concurrent;
using Lari.AI.Core.Identity.Caching;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Caching;
using Lari.AI.Runtime.Tests.Shared;
using Moq;

namespace Lari.AI.Runtime.Tests.Identity.Caching;

/// <summary>A clock the test moves by hand (the cache's lifetimes and its circuit read it).</summary>
internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>What every replica of a test talks to: the "Redis server" (epochs and values) that the fake backends share.</summary>
internal sealed class FakeSharedLayer
{
    private readonly ConcurrentDictionary<string, long> _epochs = new(StringComparer.Ordinal);
    private readonly List<FakeBackend> _backends = [];
    private long _next = 1000;

    public ConcurrentDictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    /// <summary>True: announcements are not delivered to any replica (a lost pub/sub message).</summary>
    public bool DropMessages { get; set; }

    public FakeBackend Connect()
    {
        var backend = new FakeBackend(this);
        lock (_backends)
        {
            _backends.Add(backend);
        }

        return backend;
    }

    public long Epoch(string tenant) => _epochs.GetValueOrDefault(tenant);

    /// <summary>Puts the tenant's epoch back to <paramref name="epoch"/>: a flushed or restored shared layer.</summary>
    public void Restore(string tenant, long epoch) => _epochs[tenant] = epoch;

    public long ReadEpoch(string tenant) => _epochs.GetOrAdd(tenant, _ => Interlocked.Increment(ref _next));

    public long Bump(string tenant)
    {
        var epoch = _epochs.AddOrUpdate(tenant, _ => Interlocked.Increment(ref _next), (_, current) => current + 1);
        if (!DropMessages)
        {
            FakeBackend[] targets;
            lock (_backends)
            {
                targets = [.. _backends];
            }

            foreach (var target in targets)
            {
                target.Deliver(new AccessInvalidationNotice(tenant, epoch));
            }
        }

        return epoch;
    }

    public static string Key(string tenant, string user) => tenant + "|" + user;
}

/// <summary>A shared layer with fault injection: it throws, hangs, drops writes or reports an unhealthy feed on demand.</summary>
internal sealed class FakeBackend(FakeSharedLayer server) : IAccessCacheBackend
{
    private int _reads;
    private int _writes;
    private int _bumps;

    /// <summary>Thrown by every call while set (a Redis that is down).</summary>
    public Exception? Failure { get; set; }

    /// <summary>True: every call waits until its token is cancelled (a Redis that does not answer in time).</summary>
    public bool Hang { get; set; }

    public bool FeedHealthy { get; set; } = true;

    public bool Pressure { get; set; }

    /// <summary>Runs after a write checked the epoch and before it stored: lets a test move the epoch in between.</summary>
    public Func<Task>? OnBeforeWriteCommit { get; set; }

    public int Reads => Volatile.Read(ref _reads);

    public int Writes => Volatile.Read(ref _writes);

    public int Bumps => Volatile.Read(ref _bumps);

    public bool IsInvalidationFeedHealthy => FeedHealthy;

    public event Action<AccessInvalidationNotice>? Invalidated;

    internal void Deliver(AccessInvalidationNotice notice) => Invalidated?.Invoke(notice);

    public async ValueTask<AccessCacheRead> ReadAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _reads);
        await GuardAsync(cancellationToken);
        var epoch = server.ReadEpoch(tenantId);
        return new AccessCacheRead(epoch, server.Values.GetValueOrDefault(FakeSharedLayer.Key(tenantId, userId)));
    }

    public async ValueTask<AccessCacheWriteOutcome> WriteAsync(
        string tenantId, string userId, long expectedEpoch, string value, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _writes);
        await GuardAsync(cancellationToken);
        if (Pressure)
        {
            return AccessCacheWriteOutcome.Skipped;
        }

        if (OnBeforeWriteCommit is { } hook)
        {
            await hook();
        }

        if (server.Epoch(tenantId) != expectedEpoch)
        {
            return AccessCacheWriteOutcome.EpochChanged;
        }

        server.Values[FakeSharedLayer.Key(tenantId, userId)] = value;
        return AccessCacheWriteOutcome.Stored;
    }

    public async ValueTask<long> BumpAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _bumps);
        await GuardAsync(cancellationToken);
        return server.Bump(tenantId);
    }

    private async ValueTask GuardAsync(CancellationToken cancellationToken)
    {
        if (Failure is { } failure)
        {
            throw failure;
        }

        if (Hang)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}

/// <summary>An invalidator that records what it was asked, in order.</summary>
internal sealed class RecordingInvalidator : IAccessInvalidator
{
    public List<string> Calls { get; } = [];

    public ValueTask InvalidateTenantAsync(string tenantId, string reason, CancellationToken cancellationToken = default)
    {
        lock (Calls)
        {
            Calls.Add($"before:{tenantId}:{reason}");
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask InvalidateAfterWriteAsync(string tenantId, string reason, CancellationToken cancellationToken = default)
    {
        lock (Calls)
        {
            Calls.Add($"after:{tenantId}:{reason}");
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>One replica of the host: its cache over the shared database, with counters on the store reads and a gate to pause one.</summary>
internal sealed class Replica
{
    private int _accountReads;
    private int _membershipReads;

    public Replica(
        AccessFixture database,
        IAccessCacheBackend backend,
        AccessCacheMode mode,
        ManualClock clock,
        Action<AccessCacheOptions>? configure = null)
    {
        Database = database;
        Clock = clock;
        Options = new AccessCacheOptions { Mode = mode, RedisTimeoutMilliseconds = 200 };
        configure?.Invoke(Options);

        var users = new Mock<IUserAccessStore>();
        users.Setup(store => store.GetByIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, CancellationToken>((tenant, user, token) =>
            {
                Interlocked.Increment(ref _accountReads);
                return database.Users.GetByIdAsync(tenant, user, token);
            });
        var memberships = new Mock<ITenantMembershipStore>();
        memberships.Setup(store => store.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, CancellationToken>(async (user, tenant, token) =>
            {
                Interlocked.Increment(ref _membershipReads);
                var membership = await database.Memberships.GetAsync(user, tenant, token);
                if (AfterMembershipRead is { } gate)
                {
                    await gate();
                }

                return membership;
            });

        Cache = new AccessCacheCoordinator(Options, mode, backend, new AccessCacheValueCodec(Key), clock);
        Invalidator = new CachingAccessInvalidator(Cache);
        Resolver = new CachingEffectiveAccessResolver(
            new StoreEffectiveAccessResolver(users.Object, memberships.Object, database.Profiles),
            Cache);
        Memberships = new InvalidatingTenantMembershipStore(database.Memberships, Invalidator);
        Users = new InvalidatingUserAccessStore(database.Users, Invalidator);
        Profiles = new InvalidatingAccessProfileStore(database.Profiles, Invalidator);
    }

    public static readonly byte[] Key = AccessCacheValueCodec.DeriveKey("a-test-secret-of-at-least-thirty-two-chars");

    public AccessFixture Database { get; }

    public ManualClock Clock { get; }

    public AccessCacheOptions Options { get; }

    public AccessCacheCoordinator Cache { get; }

    public IAccessInvalidator Invalidator { get; }

    public IEffectiveAccessResolver Resolver { get; }

    public InvalidatingTenantMembershipStore Memberships { get; }

    public InvalidatingUserAccessStore Users { get; }

    public InvalidatingAccessProfileStore Profiles { get; }

    /// <summary>Runs after the resolver read the membership and before it returns it (the stores answered, the lookup is "in flight").</summary>
    public Func<Task>? AfterMembershipRead { get; set; }

    /// <summary>Store reads of the resolver (an account read per store resolution).</summary>
    public int StoreResolutions => Volatile.Read(ref _accountReads);

    public int MembershipReads => Volatile.Read(ref _membershipReads);

    /// <summary>Removes every profile of the user through this replica's decorated store (a revocation).</summary>
    public async Task RevokeAsync(string tenant, string user, CancellationToken cancellationToken)
    {
        var membership = (await Database.Memberships.GetAsync(user, tenant, cancellationToken))!;
        await Memberships.UpsertAsync(membership with { ProfileIds = [] }, cancellationToken);
    }
}
