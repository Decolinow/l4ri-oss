using Lari.AI.Distribution.Redis.Claims;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Redis-specific behavior of <see cref="RedisClaimReplayStore"/> beyond the shared contract:
/// key shape, server-side expiry, and two store instances on separate connections (replicas).
/// </summary>
public sealed class RedisClaimReplayStoreTests : IAsyncLifetime
{
    private IConnectionMultiplexer? _redisA;
    private IConnectionMultiplexer? _redisB;

    public async ValueTask InitializeAsync()
    {
        _redisA = await IntegrationInfrastructure.TryConnectRedisAsync();
        _redisB = await IntegrationInfrastructure.TryConnectRedisAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_redisA is not null) await _redisA.DisposeAsync();
        if (_redisB is not null) await _redisB.DisposeAsync();
    }

    [Fact]
    public async Task TwoReplicasOnSeparateConnections_AdmitTheSamePairOnce()
    {
        var (replicaA, replicaB) = RequireStores();
        var (scope, nonce) = (UniqueScope(), Guid.NewGuid().ToString("N"));
        var expires = DateTimeOffset.UtcNow.AddMinutes(1);

        Assert.True(await replicaA.TryRegisterAsync(scope, nonce, expires, TestContext.Current.CancellationToken));
        Assert.False(await replicaB.TryRegisterAsync(scope, nonce, expires, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheKeyIsPrefixedAndGetsAServerSideTtl()
    {
        var (replicaA, _) = RequireStores();
        var (scope, nonce) = (UniqueScope(), Guid.NewGuid().ToString("N"));

        await replicaA.TryRegisterAsync(
            scope, nonce, DateTimeOffset.UtcNow.AddSeconds(40), TestContext.Current.CancellationToken);

        var key = $"lari:claim-replay:{Uri.EscapeDataString(scope)}:{nonce}";
        var ttl = await _redisA!.GetDatabase().KeyTimeToLiveAsync(key);
        Assert.NotNull(ttl);
        Assert.InRange(ttl!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(40));
    }

    [Fact]
    public async Task AnAlreadyPassedRetentionInstant_StillRegistersWithAMinimalTtl()
    {
        var (replicaA, _) = RequireStores();
        var (scope, nonce) = (UniqueScope(), Guid.NewGuid().ToString("N"));

        Assert.True(await replicaA.TryRegisterAsync(
            scope, nonce, DateTimeOffset.UtcNow.AddSeconds(-5), TestContext.Current.CancellationToken));
    }

    private (RedisClaimReplayStore A, RedisClaimReplayStore B) RequireStores()
    {
        if (_redisA is null || _redisB is null)
        {
            Assert.Skip($"Redis at {IntegrationInfrastructure.RedisEndpointForDiagnostics} is not reachable.");
        }

        return (new RedisClaimReplayStore(_redisA), new RedisClaimReplayStore(_redisB));
    }

    private static string UniqueScope() => $"it-target-{Guid.NewGuid():N}";
}
