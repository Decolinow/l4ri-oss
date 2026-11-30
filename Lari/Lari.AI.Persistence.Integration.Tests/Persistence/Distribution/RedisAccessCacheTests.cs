using System.Diagnostics;
using Lari.AI.Core.Identity.Caching;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Redis.Identity;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Caching;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The access cache against a real Redis (the Testcontainers Redis of <see cref="IntegrationInfrastructure"/>, or the one it points at):
/// the Lua scripts, the epoch, the pub/sub feed between two multiplexers, the integrity-protected value and two replicas of the resolver that
/// share one Redis and one database. Docker-backed: skipped when no Redis is reachable.
/// </summary>
public sealed class RedisAccessCacheTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _tenant = $"it-acp-{Guid.NewGuid():N}"[..18];
    private readonly List<IConnectionMultiplexer> _connections = [];
    private readonly List<RedisAccessInvalidationSubscriber> _subscribers = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var subscriber in _subscribers)
        {
            await subscriber.StopAsync(CancellationToken.None);
            subscriber.Dispose();
        }

        foreach (var connection in _connections)
        {
            await connection.DisposeAsync();
        }
    }

    private async Task<IConnectionMultiplexer> ConnectAsync()
    {
        var connection = await IntegrationInfrastructure.TryConnectRedisAsync(failOnUnavailable: false);
        if (connection is null)
        {
            Assert.Skip($"Redis at {IntegrationInfrastructure.RedisEndpointForDiagnostics} is not reachable.");
        }

        _connections.Add(connection);
        return connection;
    }

    private async Task<RedisAccessCacheBackend> BackendAsync(AccessCacheOptions? options = null, bool subscribe = false)
    {
        var connection = await ConnectAsync();
        var backend = new RedisAccessCacheBackend(() => connection, options ?? new AccessCacheOptions());
        if (subscribe)
        {
            var subscriber = new RedisAccessInvalidationSubscriber(backend);
            _subscribers.Add(subscriber);
            await subscriber.StartAsync(Ct);
            var until = DateTime.UtcNow.AddSeconds(10);
            while (!backend.IsInvalidationFeedHealthy && DateTime.UtcNow < until)
            {
                await Task.Delay(20, Ct);
            }

            Assert.True(backend.IsInvalidationFeedHealthy, "the invalidation feed did not connect");
        }

        return backend;
    }

    [Fact]
    public async Task AWriteIsRefusedWhenTheEpochMovedAndStoredWhenItDidNot()
    {
        var backend = await BackendAsync();

        var read = await backend.ReadAsync(_tenant, "u1", Ct);
        Assert.Null(read.Value);
        Assert.Equal(AccessCacheWriteOutcome.Stored, await backend.WriteAsync(_tenant, "u1", read.Epoch, "value-1", Ct));
        Assert.Equal("value-1", (await backend.ReadAsync(_tenant, "u1", Ct)).Value);

        var bumped = await backend.BumpAsync(_tenant, Ct);
        Assert.True(bumped > read.Epoch);
        Assert.Equal(AccessCacheWriteOutcome.EpochChanged, await backend.WriteAsync(_tenant, "u1", read.Epoch, "stale", Ct));
        Assert.Equal("value-1", (await backend.ReadAsync(_tenant, "u1", Ct)).Value); // still the old value, but under a new epoch: the layer above discards it
        Assert.Equal(bumped, (await backend.ReadAsync(_tenant, "u1", Ct)).Epoch);
    }

    [Fact]
    public async Task TheEpochIsSeededFromTheServerClockAndNeverGoesBackWhenTheKeyIsLost()
    {
        var backend = await BackendAsync();
        var first = await backend.BumpAsync(_tenant, Ct);
        var second = await backend.BumpAsync(_tenant, Ct);
        Assert.Equal(first + 1, second);

        // A restart or flush of the server loses the counter; the next read or bump seeds it from the clock, above anything issued before.
        await (await ConnectAsync()).GetDatabase().KeyDeleteAsync(RedisAccessCacheBackend.EpochKey(_tenant));
        var afterLoss = (await backend.ReadAsync(_tenant, "u1", Ct)).Epoch;

        Assert.True(afterLoss > second, $"{afterLoss} should be above {second}");
        Assert.True(afterLoss > DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds() * 1000);
    }

    [Fact]
    public async Task AValueExpiresAfterTheConfiguredLifetime()
    {
        var backend = await BackendAsync(new AccessCacheOptions { L2TtlSeconds = 5 });
        var epoch = (await backend.ReadAsync(_tenant, "u1", Ct)).Epoch;

        await backend.WriteAsync(_tenant, "u1", epoch, "value", Ct);

        var ttl = await (await ConnectAsync()).GetDatabase().KeyTimeToLiveAsync(RedisAccessCacheBackend.ValueKey(_tenant, "u1"));
        Assert.NotNull(ttl);
        Assert.InRange(ttl!.Value.TotalSeconds, 1, 5);
    }

    [Fact]
    public async Task ABumpIsAnnouncedToAnotherMultiplexer()
    {
        var writer = await BackendAsync();
        var listener = await BackendAsync(subscribe: true);
        var received = new TaskCompletionSource<AccessInvalidationNotice>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Invalidated += notice =>
        {
            if (notice.TenantId == _tenant)
            {
                received.TrySetResult(notice);
            }
        };

        var epoch = await writer.BumpAsync(_tenant, Ct);

        var notice = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(epoch, notice.Epoch);
    }

    private sealed class Replica
    {
        public required AccessCacheCoordinator Cache { get; init; }

        public required CachingEffectiveAccessResolver Resolver { get; init; }

        public required IUserAccessStore Users { get; init; }

        public required ITenantMembershipStore Memberships { get; init; }
    }

    private async Task<Replica> ReplicaAsync(
        InMemoryUserAccessStore users,
        InMemoryTenantMembershipStore memberships,
        InMemoryAccessProfileStore profiles,
        string secret)
    {
        var options = new AccessCacheOptions { L1TtlSeconds = 0 };
        var backend = await BackendAsync(options, subscribe: true);
        var cache = new AccessCacheCoordinator(options, AccessCacheMode.Redis, backend, new AccessCacheValueCodec(AccessCacheValueCodec.DeriveKey(secret)));
        var invalidator = new CachingAccessInvalidator(cache);
        return new Replica
        {
            Cache = cache,
            Resolver = new CachingEffectiveAccessResolver(new StoreEffectiveAccessResolver(users, memberships, profiles), cache),
            Users = new InvalidatingUserAccessStore(users, invalidator),
            Memberships = new InvalidatingTenantMembershipStore(memberships, invalidator)
        };
    }

    [Fact]
    public async Task TwoReplicasOnOneRedisAgreeRightAfterARevocation_AndAForgedValueIsIgnored()
    {
        const string secret = "an-integration-secret-of-at-least-32-characters";
        var users = new InMemoryUserAccessStore();
        var memberships = new InMemoryTenantMembershipStore();
        var profiles = new InMemoryAccessProfileStore();
        var now = DateTimeOffset.UtcNow;
        await users.UpsertAsync(new UserAccessAccount(new UserAccessProfile("u1", _tenant, "u1@example.test", "U1", [], [], true, now, now), "h", "s", 1), Ct);
        await memberships.UpsertAsync(new TenantMembership("u1", _tenant, [], [], true, now, now) { ProfileIds = ["operator"] }, Ct);
        var a = await ReplicaAsync(users, memberships, profiles, secret);
        var b = await ReplicaAsync(users, memberships, profiles, secret);

        // B warms the shared entry; A is served from it without reading the database.
        Assert.NotEmpty((await b.Resolver.ResolveAsync(_tenant, "u1", Ct))!.Permissions);
        Assert.NotEmpty((await a.Resolver.ResolveAsync(_tenant, "u1", Ct))!.Permissions);

        var membership = (await memberships.GetAsync("u1", _tenant, Ct))!;
        var slowest = TimeSpan.Zero;
        for (var round = 0; round < 20; round++)
        {
            await a.Memberships.UpsertAsync(membership with { ProfileIds = [] }, Ct);
            var stopwatch = Stopwatch.StartNew();
            var seenByB = await b.Resolver.ResolveAsync(_tenant, "u1", Ct);
            stopwatch.Stop();
            slowest = stopwatch.Elapsed > slowest ? stopwatch.Elapsed : slowest;
            Assert.Empty(seenByB!.Permissions);

            await a.Memberships.UpsertAsync(membership with { ProfileIds = ["operator"] }, Ct);
            Assert.NotEmpty((await b.Resolver.ResolveAsync(_tenant, "u1", Ct))!.Permissions);
        }

        // Someone with write access to Redis plants an administrator value under the current epoch: the MAC does not verify, the stores answer.
        var database = (await ConnectAsync()).GetDatabase();
        var epoch = (await database.StringGetAsync(RedisAccessCacheBackend.EpochKey(_tenant))).ToString();
        await database.StringSetAsync(RedisAccessCacheBackend.ValueKey(_tenant, "u1"), $"v1.{epoch}.AAAA.AAAA");
        var afterForgery = await b.Resolver.ResolveAsync(_tenant, "u1", Ct);
        Assert.False(afterForgery!.IsAdministrator);
        Assert.InRange(slowest.TotalMilliseconds, 0, 5000);
    }

    [Fact]
    public async Task ARedisThatIsGoneMakesTheResolverAnswerFromTheStores()
    {
        var users = new InMemoryUserAccessStore();
        var memberships = new InMemoryTenantMembershipStore();
        var now = DateTimeOffset.UtcNow;
        await users.UpsertAsync(new UserAccessAccount(new UserAccessProfile("u1", _tenant, "u1@example.test", "U1", [], [], true, now, now), "h", "s", 1), Ct);
        await memberships.UpsertAsync(new TenantMembership("u1", _tenant, [], [], true, now, now) { ProfileIds = ["viewer"] }, Ct);
        var options = new AccessCacheOptions { L1TtlSeconds = 0, RedisTimeoutMilliseconds = 100 };
        // The connection factory fails like a Redis that is down: no request fails, and nothing is granted from a cache.
        var backend = new RedisAccessCacheBackend(() => throw new RedisException("down"), options);
        var cache = new AccessCacheCoordinator(options, AccessCacheMode.Redis, backend, new AccessCacheValueCodec(AccessCacheValueCodec.DeriveKey("an-integration-secret-of-at-least-32-characters")));
        var resolver = new CachingEffectiveAccessResolver(new StoreEffectiveAccessResolver(users, memberships, new InMemoryAccessProfileStore()), cache);

        var first = await resolver.ResolveAsync(_tenant, "u1", Ct);
        await memberships.UpsertAsync((await memberships.GetAsync("u1", _tenant, Ct))! with { IsActive = false }, Ct);
        var afterDeactivation = await resolver.ResolveAsync(_tenant, "u1", Ct);

        Assert.NotNull(first);
        Assert.Null(afterDeactivation);
    }
}
