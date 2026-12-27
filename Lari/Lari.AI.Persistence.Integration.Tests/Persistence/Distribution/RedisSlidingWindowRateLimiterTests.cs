using System.Threading.RateLimiting;
using Lari.AI.Distribution.Redis.RateLimiting;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The Redis rate limiter against a real Redis: the limit holds across limiter instances (the replicas), a window slides, a refusal says
/// when to retry, and the key of a partition expires. This is the acceptance of scenario 8 of the replica verification plan (60 requests
/// over two replicas against a limit of 30). Needs Docker or a reachable Redis; skipped otherwise.
/// </summary>
public sealed class RedisSlidingWindowRateLimiterTests : IAsyncLifetime
{
    private IConnectionMultiplexer? _redis;

    public async ValueTask InitializeAsync() => _redis = await IntegrationInfrastructure.TryConnectRedisAsync();

    public async ValueTask DisposeAsync()
    {
        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }
    }

    private IConnectionMultiplexer Redis
    {
        get
        {
            if (_redis is null)
            {
                Assert.Skip("Redis is not reachable.");
            }

            return _redis!;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string UniquePartition() => "it-" + Guid.NewGuid().ToString("N")[..12];

    private RedisSlidingWindowRateLimiter NewReplica(string partition, int limit, TimeSpan window, int segments = 4)
        => new(Redis.GetDatabase(), "it-policy", partition, limit, window, segments, timeout: TimeSpan.FromSeconds(5));

    private static async Task<int> AdmittedAsync(IReadOnlyList<RedisSlidingWindowRateLimiter> replicas, int requests)
    {
        var admitted = 0;
        for (var i = 0; i < requests; i++)
        {
            using var lease = await replicas[i % replicas.Count].AcquireAsync(1, Ct);
            if (lease.IsAcquired)
            {
                admitted++;
            }
        }

        return admitted;
    }

    [Fact]
    public async Task SixtyRequestsSpreadOverTwoReplicas_AgainstALimitOfThirty_AdmitThirty()
    {
        var partition = UniquePartition();
        using var replicaA = NewReplica(partition, 30, TimeSpan.FromMinutes(1));
        using var replicaB = NewReplica(partition, 30, TimeSpan.FromMinutes(1));

        var admitted = await AdmittedAsync([replicaA, replicaB], 60);

        Assert.Equal(30, admitted);
    }

    [Fact]
    public async Task ConcurrentRequestsOverTwoReplicas_NeverAdmitMoreThanTheLimit()
    {
        var partition = UniquePartition();
        using var replicaA = NewReplica(partition, 30, TimeSpan.FromMinutes(1));
        using var replicaB = NewReplica(partition, 30, TimeSpan.FromMinutes(1));

        var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(async i =>
        {
            using var lease = await (i % 2 == 0 ? replicaA : replicaB).AcquireAsync(1, Ct);
            return lease.IsAcquired;
        }));

        Assert.Equal(30, results.Count(admitted => admitted));
    }

    [Fact]
    public async Task APartitionDoesNotConsumeAnothersLimit()
    {
        using var one = NewReplica(UniquePartition(), 2, TimeSpan.FromMinutes(1));
        using var two = NewReplica(UniquePartition(), 2, TimeSpan.FromMinutes(1));

        Assert.Equal(2, await AdmittedAsync([one], 5));
        Assert.Equal(2, await AdmittedAsync([two], 5));
    }

    [Fact]
    public async Task TheWindowSlides_AndPermitsComeBackAfterIt()
    {
        var partition = UniquePartition();
        using var limiter = NewReplica(partition, 3, TimeSpan.FromSeconds(2));

        Assert.Equal(3, await AdmittedAsync([limiter], 5));

        await Task.Delay(TimeSpan.FromMilliseconds(2_700), Ct);

        Assert.Equal(3, await AdmittedAsync([limiter], 5));
    }

    [Fact]
    public async Task ARefusal_SaysWhenToTryAgain_WithinTheWindow()
    {
        using var limiter = NewReplica(UniquePartition(), 1, TimeSpan.FromSeconds(8));
        using var admitted = await limiter.AcquireAsync(1, Ct);
        Assert.True(admitted.IsAcquired);

        using var refused = await limiter.AcquireAsync(1, Ct);

        Assert.False(refused.IsAcquired);
        Assert.True(refused.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter));
        Assert.InRange(retryAfter, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task TheKeyExpiresTwoWindowsAfterTheLastUse()
    {
        var partition = UniquePartition();
        var key = (RedisKey)RedisSlidingWindowRateLimiter.KeyOf("it-policy", partition);
        using var limiter = NewReplica(partition, 5, TimeSpan.FromSeconds(1), segments: 1);

        using var lease = await limiter.AcquireAsync(1, Ct);
        Assert.True(lease.IsAcquired);

        var ttl = await Redis.GetDatabase().KeyTimeToLiveAsync(key);
        Assert.NotNull(ttl);
        Assert.InRange(ttl!.Value, TimeSpan.Zero, TimeSpan.FromSeconds(2));

        await Task.Delay(TimeSpan.FromMilliseconds(2_300), Ct);

        Assert.False(await Redis.GetDatabase().KeyExistsAsync(key));
    }

    [Fact]
    public async Task TheStatisticsCountTheLeasesRedisAnswered_AndTheCircuitStaysClosed()
    {
        var circuit = new RedisRateLimiterCircuit();
        using var limiter = new RedisSlidingWindowRateLimiter(
            Redis.GetDatabase(), "it-policy", UniquePartition(), 2, TimeSpan.FromMinutes(1), 4, timeout: TimeSpan.FromSeconds(5), circuit: circuit);

        using (var first = await limiter.AcquireAsync(1, Ct)) { Assert.True(first.IsAcquired); }
        using (var second = await limiter.AcquireAsync(1, Ct)) { Assert.True(second.IsAcquired); }
        using (var third = await limiter.AcquireAsync(1, Ct)) { Assert.False(third.IsAcquired); }

        var statistics = limiter.GetStatistics();
        Assert.NotNull(statistics);
        Assert.Equal(2, statistics.TotalSuccessfulLeases);
        Assert.Equal(1, statistics.TotalFailedLeases);
        Assert.False(circuit.IsOpen);
    }
}
