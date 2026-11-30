using Lari.AI.Core.Conversations.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Conversations;

/// <summary>
/// Behavioral contract every <see cref="ILargeInputQuotaStore"/> adapter must satisfy, independent of backing storage. Subclass and
/// implement <see cref="CreateStoreAsync"/>; return <c>null</c> when the backing infrastructure is not reachable so the tests skip.
/// Each test uses its own tenant, so a shared database needs no cleanup between them.
/// </summary>
public abstract class LargeInputQuotaStoreContractTests : IAsyncLifetime
{
    private ILargeInputQuotaStore? _store;

    protected abstract Task<ILargeInputQuotaStore?> CreateStoreAsync();

    /// <summary>
    /// A second instance of the adapter over the same backing storage (another replica). The default returns the same instance, which is the
    /// right answer for a process-local store.
    /// </summary>
    protected virtual Task<ILargeInputQuotaStore?> CreateSecondInstanceAsync(ILargeInputQuotaStore first)
        => Task.FromResult<ILargeInputQuotaStore?>(first);

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ILargeInputQuotaStore Store
    {
        get
        {
            if (_store is null)
            {
                Assert.Skip("The chat input quota store's backing infrastructure is not reachable.");
            }

            return _store!;
        }
    }

    private static string NewTenant() => "tenant-" + Guid.NewGuid().ToString("N");

    private static string NewSession() => Guid.NewGuid().ToString();

    private static LargeInputQuotaLimits Limits(int files = 100, long sessionBytes = 1_000_000, long userBytes = 10_000_000)
        => new(files, sessionBytes, userBytes);

    private static async Task<LargeInputQuotaResult> ReserveAsync(
        ILargeInputQuotaStore store, string tenant, string user, string session, long bytes, LargeInputQuotaLimits limits)
        => await store.TryReserveAsync(tenant, user, session, bytes, limits, Ct);

    [Fact]
    public async Task Reserve_WithinTheCaps_IsAccepted()
    {
        var result = await ReserveAsync(Store, NewTenant(), "user-1", NewSession(), 100, Limits());

        Assert.True(result.Accepted);
        Assert.Null(result.RefusedKey);
    }

    [Fact]
    public async Task Reserve_OverTheSessionFileCap_IsRefusedWithItsKey()
    {
        var (tenant, session) = (NewTenant(), NewSession());
        var limits = Limits(files: 2);
        Assert.True((await ReserveAsync(Store, tenant, "user-1", session, 10, limits)).Accepted);
        Assert.True((await ReserveAsync(Store, tenant, "user-1", session, 10, limits)).Accepted);

        var refused = await ReserveAsync(Store, tenant, "user-1", session, 10, limits);

        Assert.False(refused.Accepted);
        Assert.Equal(LargeInputQuotaKeys.FilesPerSession, refused.RefusedKey);
        Assert.Equal(2, refused.Limit);
        Assert.Equal(2, refused.Current);
    }

    [Fact]
    public async Task Reserve_OverTheSessionByteCap_IsRefused()
    {
        var (tenant, session) = (NewTenant(), NewSession());
        var limits = Limits(sessionBytes: 1_000);
        Assert.True((await ReserveAsync(Store, tenant, "user-1", session, 600, limits)).Accepted);

        var refused = await ReserveAsync(Store, tenant, "user-1", session, 600, limits);

        Assert.False(refused.Accepted);
        Assert.Equal(LargeInputQuotaKeys.BytesPerSession, refused.RefusedKey);
        Assert.Equal(1_000, refused.Limit);
        Assert.Equal(600, refused.Current);
        // The refused reservation counted nothing: what is left still fits.
        Assert.True((await ReserveAsync(Store, tenant, "user-1", session, 400, limits)).Accepted);
    }

    [Fact]
    public async Task Reserve_OverTheUserCap_AcrossSessions_IsRefused()
    {
        var tenant = NewTenant();
        var limits = Limits(sessionBytes: 1_000, userBytes: 1_500);
        Assert.True((await ReserveAsync(Store, tenant, "user-1", NewSession(), 900, limits)).Accepted);
        var second = NewSession();

        var refused = await ReserveAsync(Store, tenant, "user-1", second, 700, limits);

        Assert.False(refused.Accepted);
        Assert.Equal(LargeInputQuotaKeys.BytesPerUser, refused.RefusedKey);
        Assert.Equal(1_500, refused.Limit);
        Assert.Equal(900, refused.Current);
        // The session that was refused kept nothing, and another user is not counted against this one.
        Assert.True((await ReserveAsync(Store, tenant, "user-1", second, 600, limits)).Accepted);
        Assert.True((await ReserveAsync(Store, tenant, "user-2", NewSession(), 900, limits)).Accepted);
    }

    [Fact]
    public async Task Release_FreesTheSpace()
    {
        var (tenant, session) = (NewTenant(), NewSession());
        var limits = Limits(files: 1, sessionBytes: 1_000, userBytes: 1_000);
        Assert.True((await ReserveAsync(Store, tenant, "user-1", session, 800, limits)).Accepted);
        Assert.False((await ReserveAsync(Store, tenant, "user-1", session, 100, limits)).Accepted);

        await Store.ReleaseAsync(tenant, "user-1", session, 800, Ct);

        Assert.True((await ReserveAsync(Store, tenant, "user-1", session, 800, limits)).Accepted);
    }

    [Fact]
    public async Task Release_NeverGoesBelowZero()
    {
        var (tenant, session) = (NewTenant(), NewSession());
        var limits = Limits(files: 1, sessionBytes: 1_000, userBytes: 1_000);
        Assert.True((await ReserveAsync(Store, tenant, "user-1", session, 100, limits)).Accepted);

        await Store.ReleaseAsync(tenant, "user-1", session, 5_000, Ct);
        await Store.ReleaseAsync(tenant, "user-1", session, 5_000, Ct);

        // Had the counters gone negative, a second reservation would pass the one-file cap.
        Assert.True((await ReserveAsync(Store, tenant, "user-1", session, 100, limits)).Accepted);
        Assert.False((await ReserveAsync(Store, tenant, "user-1", session, 100, limits)).Accepted);
    }

    [Fact]
    public async Task SetSessionUsage_ReplacesTheCounters()
    {
        var (tenant, session) = (NewTenant(), NewSession());
        var limits = Limits(files: 3, sessionBytes: 1_000, userBytes: 1_000);
        Assert.True((await ReserveAsync(Store, tenant, "user-1", session, 900, limits)).Accepted);
        Assert.False((await ReserveAsync(Store, tenant, "user-1", session, 200, limits)).Accepted);

        // The recount found that only 300 bytes in one file are really there.
        await Store.SetSessionUsageAsync(tenant, "user-1", session, 1, 300, Ct);

        Assert.True((await ReserveAsync(Store, tenant, "user-1", session, 600, limits)).Accepted);
        // The user's total moved with the session: 300 + 600 = 900 of 1,000.
        Assert.False((await ReserveAsync(Store, tenant, "user-1", NewSession(), 200, limits)).Accepted);

        await Store.SetSessionUsageAsync(tenant, "user-1", session, 0, 0, Ct);

        Assert.True((await ReserveAsync(Store, tenant, "user-1", NewSession(), 900, limits)).Accepted);
    }

    [Fact]
    public async Task DeleteSession_TakesItsBytesOutOfTheUsersTotal()
    {
        var tenant = NewTenant();
        var (first, second) = (NewSession(), NewSession());
        var limits = Limits(sessionBytes: 1_000, userBytes: 1_000);
        Assert.True((await ReserveAsync(Store, tenant, "user-1", first, 800, limits)).Accepted);
        Assert.False((await ReserveAsync(Store, tenant, "user-1", second, 800, limits)).Accepted);

        await Store.DeleteSessionAsync(tenant, "user-1", first, Ct);

        Assert.True((await ReserveAsync(Store, tenant, "user-1", second, 800, limits)).Accepted);
    }

    [Fact]
    public async Task ParallelReserves_NeverPassTheCaps()
    {
        var (tenant, session) = (NewTenant(), NewSession());
        var limits = Limits(files: 10);

        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(async () => await ReserveAsync(Store, tenant, "user-1", session, 10, limits))));

        Assert.Equal(10, results.Count(result => result.Accepted));
        Assert.All(results.Where(result => !result.Accepted), result => Assert.Equal(LargeInputQuotaKeys.FilesPerSession, result.RefusedKey));
    }

    [Fact]
    public async Task ParallelReserves_AcrossSessions_NeverPassTheUserCap()
    {
        var tenant = NewTenant();
        var limits = Limits(sessionBytes: 1_000, userBytes: 1_000);

        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(async () => await ReserveAsync(Store, tenant, "user-1", NewSession(), 100, limits))));

        Assert.Equal(10, results.Count(result => result.Accepted));
    }

    [Fact]
    public async Task TwoInstancesOverOneStore_ShareTheCaps()
    {
        var first = Store;
        var second = await CreateSecondInstanceAsync(first);
        Assert.NotNull(second);
        var (tenant, session) = (NewTenant(), NewSession());
        var limits = Limits(files: 10, sessionBytes: 1_000_000, userBytes: 1_000_000);

        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(index => Task.Run(async () =>
            await ReserveAsync(index % 2 == 0 ? first : second!, tenant, "user-1", session, 10, limits))));

        Assert.Equal(10, results.Count(result => result.Accepted));

        // A release on one instance frees the space for the other.
        await first.ReleaseAsync(tenant, "user-1", session, 10, Ct);
        Assert.True((await ReserveAsync(second!, tenant, "user-1", session, 10, limits)).Accepted);
        Assert.False((await ReserveAsync(first, tenant, "user-1", session, 10, limits)).Accepted);
    }
}
