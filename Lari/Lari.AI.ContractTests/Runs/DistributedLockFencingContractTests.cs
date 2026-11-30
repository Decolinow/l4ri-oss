using Lari.AI.Core.Shared.Concurrency;
using Xunit;

namespace Lari.AI.ContractTests.Runs;

/// <summary>
/// Behavioral contract of <see cref="IDistributedLockHandle.FencingToken"/> for every lock service that issues fencing tokens:
/// each acquisition of a resource gets a token greater than that of every earlier acquisition of it, whether the earlier lease
/// was released or expired, and the token of a handle does not change when it is renewed. Subclass and implement
/// <see cref="CreateLockServiceAsync"/>; return <c>null</c> when the backing infrastructure is not reachable and the tests skip.
/// </summary>
public abstract class DistributedLockFencingContractTests : IAsyncLifetime
{
    private IDistributedLockService? _locks;

    protected abstract Task<IDistributedLockService?> CreateLockServiceAsync();

    /// <summary>Override to release adapter-specific resources after each test.</summary>
    protected virtual ValueTask DisposeLockServiceAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _locks = await CreateLockServiceAsync();

    public ValueTask DisposeAsync() => DisposeLockServiceAsync();

    private static string Key() => $"fencing-contract:{Guid.NewGuid():N}";

    private IDistributedLockService Require()
    {
        if (_locks is null)
        {
            Assert.Skip("This lock service's backing infrastructure is not reachable.");
        }

        return _locks;
    }

    [Fact]
    public async Task EveryAcquisitionAfterARelease_GetsAHigherToken()
    {
        var locks = Require();
        var key = Key();
        var previous = 0L;

        for (var i = 0; i < 4; i++)
        {
            var handle = await locks.AcquireLockAsync(key, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.NotNull(handle);
            Assert.True(handle!.FencingToken > previous, $"token {handle.FencingToken} must exceed {previous}");
            previous = handle.FencingToken;
            await handle.ReleaseAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ATakeoverAfterTheLeaseExpired_GetsAHigherTokenThanTheHolderItReplaced()
    {
        var locks = Require();
        var key = Key();
        var first = await locks.AcquireLockAsync(key, TimeSpan.FromMilliseconds(150), TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        await Task.Delay(500, TestContext.Current.CancellationToken);

        var second = await locks.AcquireLockAsync(key, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.NotNull(second);
        Assert.True(second!.FencingToken > first!.FencingToken);
        await second.ReleaseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ARefusedAcquisition_DoesNotConsumeAToken()
    {
        var locks = Require();
        var key = Key();
        var first = await locks.AcquireLockAsync(key, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.NotNull(first);

        Assert.Null(await locks.AcquireLockAsync(key, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Null(await locks.AcquireLockAsync(key, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        await first!.ReleaseAsync(TestContext.Current.CancellationToken);

        var next = await locks.AcquireLockAsync(key, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(first.FencingToken + 1, next!.FencingToken);
        await next.ReleaseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TheTokenOfAHandle_DoesNotChangeWhenItIsRenewed()
    {
        var locks = Require();
        var handle = await locks.AcquireLockAsync(Key(), TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.NotNull(handle);
        var token = handle!.FencingToken;

        Assert.True(await handle.RenewAsync(TestContext.Current.CancellationToken));

        Assert.Equal(token, handle.FencingToken);
        await handle.ReleaseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DifferentResources_KeepTheirOwnTokens()
    {
        var locks = Require();
        // The first token of a resource is not part of the contract (a Redis counter that does not exist yet is seeded from the clock),
        // but the progression is: the acquisitions of one resource do not move the counter of another.
        var keyA = Key();
        var keyB = Key();
        for (var i = 0; i < 3; i++)
        {
            var handleA = await locks.AcquireLockAsync(keyA, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.NotNull(handleA);
            await handleA!.ReleaseAsync(TestContext.Current.CancellationToken);
        }

        var b = await locks.AcquireLockAsync(keyB, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.NotNull(b);
        await b!.ReleaseAsync(TestContext.Current.CancellationToken);

        var again = await locks.AcquireLockAsync(keyB, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal(b.FencingToken + 1, again!.FencingToken);
        await again.ReleaseAsync(TestContext.Current.CancellationToken);
    }
}
