using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Identity;

/// <summary>
/// Behavioral contract of <see cref="IUserAccessStore.SetActiveAsync"/> for every <see cref="IUserAccessStore"/>: it changes only the
/// active flag and the update stamp (never the password hash, the MFA material or the external logins another request may have changed
/// after the caller read the account), it is scoped to one tenant and one user, and it reports whether the account exists. Every test
/// uses its own tenant ids.
/// </summary>
public abstract class UserAccessStoreContractTests : IAsyncLifetime
{
    private IUserAccessStore? _store;

    protected abstract Task<IUserAccessStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task SetActive_ChangesOnlyTheFlagAndTheStamp()
    {
        var store = RequireStore();
        var tenant = NewId();
        var account = Account(tenant, "u1") with { MfaEnabled = true };
        await store.UpsertAsync(account, Ct);

        var stamp = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        Assert.True(await store.SetActiveAsync(tenant, "u1", false, stamp, Ct));

        var loaded = await store.GetByIdAsync(tenant, "u1", Ct);
        Assert.NotNull(loaded);
        Assert.False(loaded.Profile.IsActive);
        Assert.Equal(stamp, loaded.Profile.UpdatedAt);
        Assert.Equal("hash", loaded.PasswordHash);
        Assert.Equal("salt", loaded.PasswordSalt);
        Assert.Equal(1000, loaded.PasswordIterations);
        Assert.True(loaded.MfaEnabled);
        Assert.Equal(account.Profile.Email, loaded.Profile.Email);
    }

    [Fact]
    public async Task SetActive_DoesNotOverwriteAPasswordChangedAfterTheAccountWasRead()
    {
        var store = RequireStore();
        var tenant = NewId();
        var staleRead = Account(tenant, "u1");
        await store.UpsertAsync(staleRead, Ct);
        await store.UpsertAsync(staleRead with { PasswordHash = "new-hash", PasswordSalt = "new-salt" }, Ct);

        Assert.True(await store.SetActiveAsync(tenant, "u1", false, DateTimeOffset.UtcNow, Ct));

        var loaded = await store.GetByIdAsync(tenant, "u1", Ct);
        Assert.Equal("new-hash", loaded!.PasswordHash);
        Assert.Equal("new-salt", loaded.PasswordSalt);
        Assert.False(loaded.Profile.IsActive);
    }

    [Fact]
    public async Task SetActive_CanReactivateAnAccount()
    {
        var store = RequireStore();
        var tenant = NewId();
        await store.UpsertAsync(Account(tenant, "u1", isActive: false), Ct);

        Assert.True(await store.SetActiveAsync(tenant, "u1", true, DateTimeOffset.UtcNow, Ct));

        Assert.True((await store.GetByIdAsync(tenant, "u1", Ct))!.Profile.IsActive);
    }

    [Fact]
    public async Task SetActive_IsScopedToTheTenantAndTheUser()
    {
        var store = RequireStore();
        var tenant = NewId();
        var other = NewId();
        await store.UpsertAsync(Account(tenant, "u1"), Ct);
        await store.UpsertAsync(Account(tenant, "u2"), Ct);
        await store.UpsertAsync(Account(other, "u1"), Ct);

        Assert.True(await store.SetActiveAsync(tenant, "u1", false, DateTimeOffset.UtcNow, Ct));

        Assert.False((await store.GetByIdAsync(tenant, "u1", Ct))!.Profile.IsActive);
        Assert.True((await store.GetByIdAsync(tenant, "u2", Ct))!.Profile.IsActive);
        Assert.True((await store.GetByIdAsync(other, "u1", Ct))!.Profile.IsActive);
    }

    [Fact]
    public async Task SetActive_ReportsAMissingAccount()
    {
        var store = RequireStore();

        Assert.False(await store.SetActiveAsync(NewId(), "nobody", false, DateTimeOffset.UtcNow, Ct));
    }

    [Fact]
    public async Task Delete_RemovesOnlyThatAccountOfThatTenant()
    {
        var store = RequireStore();
        var tenant = NewId();
        var other = NewId();
        await store.UpsertAsync(Account(tenant, "u1", isActive: false), Ct);
        await store.UpsertAsync(Account(tenant, "u2"), Ct);
        await store.UpsertAsync(Account(other, "u1"), Ct);

        Assert.True(await store.DeleteAsync(tenant, "u1", Ct));
        Assert.False(await store.DeleteAsync(tenant, "u1", Ct));

        Assert.Null(await store.GetByIdAsync(tenant, "u1", Ct));
        Assert.DoesNotContain(await store.ListProfilesAsync(tenant, Ct), profile => profile.UserId == "u1");
        Assert.NotNull(await store.GetByIdAsync(tenant, "u2", Ct));
        Assert.NotNull(await store.GetByIdAsync(other, "u1", Ct));
    }

    private static UserAccessAccount Account(string tenant, string userId, bool isActive = true)
    {
        var now = new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
        return new UserAccessAccount(
            new UserAccessProfile(userId, tenant, $"{userId}-{tenant}@example.test", userId, [], [], isActive, now, now) { UserName = $"{userId}-{tenant}" },
            "hash",
            "salt",
            1000);
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private IUserAccessStore RequireStore()
    {
        Assert.SkipWhen(_store is null, "The backing infrastructure for this user access store is not available.");
        return _store!;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
