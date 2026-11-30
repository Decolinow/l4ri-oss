using Lari.AI.Distribution.Redis.Locks;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Exercises <see cref="RedisDistributedLockService"/> against the real k3d
/// Redis instance (see <see cref="IntegrationInfrastructure"/>) instead of a
/// fake — this is the piece the unit tests in Lari.AI.Runtime.Tests can only
/// mock, so contention, TTL expiry, and the owner-token compare-and-swap
/// semantics were never verified against an actual Redis server before.
/// </summary>
public sealed class RedisDistributedLockServiceTests : IAsyncLifetime
{
    private StackExchange.Redis.IConnectionMultiplexer? _redis;
    private RedisDistributedLockService? _lockService;

    public async ValueTask InitializeAsync()
    {
        _redis = await IntegrationInfrastructure.TryConnectRedisAsync();
        if (_redis is not null)
        {
            _lockService = new RedisDistributedLockService(_redis);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }
    }

    [Fact]
    public async Task AcquireLockAsync_WhileHeld_SecondAcquireForSameKeyFails()
    {
        var lockService = RequireLockService();
        var resourceKey = UniqueKey();

        await using var first = await lockService.AcquireLockAsync(resourceKey, TimeSpan.FromSeconds(30), cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(first);

        var second = await lockService.AcquireLockAsync(resourceKey, TimeSpan.FromSeconds(30), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(second);
    }

    [Fact]
    public async Task AcquireLockAsync_AfterRelease_CanBeReacquiredByAnyone()
    {
        var lockService = RequireLockService();
        var resourceKey = UniqueKey();

        var first = await lockService.AcquireLockAsync(resourceKey, TimeSpan.FromSeconds(30), cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        await first!.ReleaseAsync(cancellationToken: TestContext.Current.CancellationToken);

        await using var second = await lockService.AcquireLockAsync(resourceKey, TimeSpan.FromSeconds(30), cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(second);
    }

    [Fact]
    public async Task AcquireLockAsync_AfterTtlExpiry_CanBeReacquiredEvenWithoutRelease()
    {
        var lockService = RequireLockService();
        var resourceKey = UniqueKey();

        var first = await lockService.AcquireLockAsync(resourceKey, TimeSpan.FromMilliseconds(200), cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        await Task.Delay(TimeSpan.FromMilliseconds(600), cancellationToken: TestContext.Current.CancellationToken);

        await using var second = await lockService.AcquireLockAsync(resourceKey, TimeSpan.FromSeconds(30), cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(second);
    }

    [Fact]
    public async Task RenewAsync_WhileStillOwner_ExtendsTheLeaseAndSucceeds()
    {
        var lockService = RequireLockService();
        var resourceKey = UniqueKey();

        await using var handle = await lockService.AcquireLockAsync(resourceKey, TimeSpan.FromSeconds(1), cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(handle);

        // Elapse most of the original TTL before renewing (leaving margin
        // for real Redis round-trip latency), so the assertion below only
        // holds if renewal actually reset the expiry clock.
        await Task.Delay(TimeSpan.FromMilliseconds(700), cancellationToken: TestContext.Current.CancellationToken);
        var renewed = await handle!.RenewAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(renewed);

        // By now more time has passed than the original 1s TTL allowed for,
        // but comfortably less than the 1s the renewal just reset it to.
        await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken: TestContext.Current.CancellationToken);
        var contendingAcquire = await lockService.AcquireLockAsync(resourceKey, TimeSpan.FromSeconds(30), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(contendingAcquire);
    }

    [Fact]
    public async Task RenewAsync_AfterOwnershipWasLostToAnotherHolder_ReturnsFalse()
    {
        var lockService = RequireLockService();
        var resourceKey = UniqueKey();

        var original = await lockService.AcquireLockAsync(resourceKey, TimeSpan.FromMilliseconds(200), cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(original);
        await Task.Delay(TimeSpan.FromMilliseconds(600), cancellationToken: TestContext.Current.CancellationToken);
        await using var newOwner = await lockService.AcquireLockAsync(resourceKey, TimeSpan.FromSeconds(30), cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(newOwner);

        var renewedByOriginal = await original!.RenewAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(renewedByOriginal);
    }

    private RedisDistributedLockService RequireLockService()
    {
        if (_lockService is null)
        {
            Assert.Skip($"Redis at {IntegrationInfrastructure.RedisEndpointForDiagnostics} is not reachable.");
        }

        return _lockService;
    }

    private static string UniqueKey() => $"it-lock-{Guid.NewGuid():N}";
}
