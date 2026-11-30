using Lari.AI.Core.Shared.Concurrency;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IClaimReplayStore"/> adapter must satisfy: atomic
/// one-time registration of a (scope, nonce) pair, scope isolation, and expiry. Each test
/// uses fresh random scopes and nonces, so adapters that share infrastructure stay isolated.
/// </summary>
public abstract class ClaimReplayStoreContractTests : IAsyncLifetime
{
    private IClaimReplayStore? _store;

    protected abstract Task<IClaimReplayStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task TryRegisterAsync_TheFirstTime_ReturnsTrue()
    {
        var store = RequireStore();

        Assert.True(await store.TryRegisterAsync(NewScope(), NewNonce(), InOneMinute(), Ct));
    }

    [Fact]
    public async Task TryRegisterAsync_ForTheSamePairAgain_ReturnsFalse()
    {
        var store = RequireStore();
        var (scope, nonce) = (NewScope(), NewNonce());

        Assert.True(await store.TryRegisterAsync(scope, nonce, InOneMinute(), Ct));
        Assert.False(await store.TryRegisterAsync(scope, nonce, InOneMinute(), Ct));
    }

    [Fact]
    public async Task TryRegisterAsync_TheSameNonceInAnotherScope_IsIndependent()
    {
        var store = RequireStore();
        var nonce = NewNonce();

        Assert.True(await store.TryRegisterAsync(NewScope(), nonce, InOneMinute(), Ct));
        Assert.True(await store.TryRegisterAsync(NewScope(), nonce, InOneMinute(), Ct));
    }

    [Fact]
    public async Task TryRegisterAsync_ScopeAndNonceContainingSeparators_DoNotCollide()
    {
        var store = RequireStore();
        var id = Guid.NewGuid().ToString("N");

        Assert.True(await store.TryRegisterAsync($"a:{id}", "b", InOneMinute(), Ct));
        Assert.True(await store.TryRegisterAsync("a", $"{id}:b", InOneMinute(), Ct));
    }

    [Fact]
    public async Task TryRegisterAsync_ConcurrentPresentations_AdmitExactlyOne()
    {
        var store = RequireStore();
        var (scope, nonce) = (NewScope(), NewNonce());

        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ =>
            Task.Run(async () => await store.TryRegisterAsync(scope, nonce, InOneMinute(), Ct), Ct)));

        Assert.Equal(1, results.Count(registered => registered));
    }

    [Fact]
    public async Task TryRegisterAsync_AfterTheRetentionInstant_AllowsTheNonceAgain()
    {
        var store = RequireStore();
        var (scope, nonce) = (NewScope(), NewNonce());

        Assert.True(await store.TryRegisterAsync(scope, nonce, DateTimeOffset.UtcNow.AddMilliseconds(300), Ct));
        await Task.Delay(TimeSpan.FromMilliseconds(900), Ct);

        Assert.True(await store.TryRegisterAsync(scope, nonce, InOneMinute(), Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset InOneMinute() => DateTimeOffset.UtcNow.AddMinutes(1);

    private static string NewScope() => $"target-{Guid.NewGuid():N}";

    private static string NewNonce() => Guid.NewGuid().ToString("N");

    private IClaimReplayStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("The claim replay store under test is not reachable.");
        }

        return _store;
    }
}
