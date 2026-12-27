using Lari.AI.Distribution.Redis.Locks;
using Lari.AI.Runtime.Shared.Concurrency;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// <see cref="DistributedLockRenewal"/> against a real Redis: work that runs longer than the lease keeps it, so another node cannot start the
/// same work in parallel, and work whose lease is taken away is cancelled.
/// </summary>
public sealed class RedisLockRenewalTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IConnectionMultiplexer? _redis;

    public async ValueTask InitializeAsync() => _redis = await IntegrationInfrastructure.TryConnectRedisAsync();

    public async ValueTask DisposeAsync()
    {
        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }
    }

    [Fact]
    public async Task WorkLongerThanTheLease_KeepsTheLockSoNoOtherNodeRunsItInParallel()
    {
        var service = new RedisDistributedLockService(RequireRedis());
        var key = $"it-renewal-{Guid.NewGuid():N}";
        await using var handle = await service.AcquireLockAsync(key, TimeSpan.FromSeconds(1.5), Ct);
        Assert.NotNull(handle);

        var otherNodeGotIt = false;
        var held = await DistributedLockRenewal.RunWithRenewalAsync(
            handle,
            TimeProvider.System,
            async token =>
            {
                // Four seconds of work against a lease of 1.5: without renewal the lock would be free after 1.5 seconds.
                for (var i = 0; i < 8; i++)
                {
                    await Task.Delay(500, token);
                    if (i >= 3)
                    {
                        var other = await service.AcquireLockAsync(key, TimeSpan.FromSeconds(30), Ct);
                        otherNodeGotIt |= other is not null;
                        if (other is not null)
                        {
                            await other.ReleaseAsync(Ct);
                        }
                    }
                }
            },
            Ct);

        Assert.True(held);
        Assert.False(otherNodeGotIt);
    }

    [Fact]
    public async Task WorkWhoseLeaseIsTakenAway_IsCancelled_AndReportsTheLoss()
    {
        var redis = RequireRedis();
        var service = new RedisDistributedLockService(redis);
        var key = $"it-renewal-{Guid.NewGuid():N}";
        await using var handle = await service.AcquireLockAsync(key, TimeSpan.FromSeconds(1.5), Ct);
        Assert.NotNull(handle);

        // Another node took the lease over: the key now holds a foreign owner token.
        await redis.GetDatabase().StringSetAsync($"lari:lock:{key}", "someone-else", TimeSpan.FromSeconds(30));

        var cancelled = false;
        var held = await DistributedLockRenewal.RunWithRenewalAsync(
            handle,
            TimeProvider.System,
            async token =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), token);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    throw;
                }
            },
            Ct);

        Assert.False(held);
        Assert.True(cancelled);
        await redis.GetDatabase().KeyDeleteAsync($"lari:lock:{key}");
    }

    private IConnectionMultiplexer RequireRedis()
        => _redis ?? throw new InvalidOperationException("Redis is not available.");
}
