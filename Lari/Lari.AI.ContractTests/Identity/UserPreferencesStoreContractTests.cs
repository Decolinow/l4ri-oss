using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Identity;

/// <summary>
/// Behavioral contract every <see cref="IUserPreferencesStore"/> must satisfy: an unknown user has no document, an upsert
/// round-trips the values and the time, a second upsert replaces the whole document, users and tenants stay isolated, and ids
/// are matched without case or surrounding spaces. Every test uses its own ids, so adapters that share infrastructure stay isolated.
/// </summary>
public abstract class UserPreferencesStoreContractTests : IAsyncLifetime
{
    private IUserPreferencesStore? _store;

    protected abstract Task<IUserPreferencesStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task Get_WhenNothingWasSaved_ReturnsNull()
    {
        var store = RequireStore();

        Assert.Null(await store.GetAsync(NewId(), NewId(), Ct));
    }

    [Fact]
    public async Task Upsert_ThenGet_RoundTripsTheValuesAndTheTime()
    {
        var store = RequireStore();
        var tenant = NewId();
        var user = NewId();
        var updatedAt = DateTimeOffset.UtcNow;

        var saved = await store.UpsertAsync(Document(tenant, user, updatedAt, ("theme", "dark"), ("density", "compact"), ("locale", "pt-BR")), Ct);
        var loaded = await store.GetAsync(tenant, user, Ct);

        Assert.NotNull(loaded);
        Assert.Equal(saved.Values, loaded.Values);
        Assert.Equal("dark", loaded.Values["theme"]);
        Assert.Equal("compact", loaded.Values["density"]);
        Assert.Equal("pt-BR", loaded.Values["locale"]);
        Assert.Equal(3, loaded.Values.Count);
        Assert.Equal(updatedAt.ToUnixTimeMilliseconds(), loaded.UpdatedAt.ToUnixTimeMilliseconds());
        Assert.Equal(tenant, loaded.TenantId, ignoreCase: true);
        Assert.Equal(user, loaded.UserId, ignoreCase: true);
    }

    [Fact]
    public async Task Upsert_ReplacesTheWholeDocument()
    {
        var store = RequireStore();
        var tenant = NewId();
        var user = NewId();

        await store.UpsertAsync(Document(tenant, user, DateTimeOffset.UtcNow, ("theme", "dark"), ("density", "compact")), Ct);
        await store.UpsertAsync(Document(tenant, user, DateTimeOffset.UtcNow, ("sendMode", "modifier")), Ct);
        var loaded = await store.GetAsync(tenant, user, Ct);

        Assert.NotNull(loaded);
        Assert.Equal(new Dictionary<string, string> { ["sendMode"] = "modifier" }, loaded.Values);
    }

    [Fact]
    public async Task Upsert_WithAnEmptyDocument_StoresAnEmptyDocument()
    {
        var store = RequireStore();
        var tenant = NewId();
        var user = NewId();

        await store.UpsertAsync(Document(tenant, user, DateTimeOffset.UtcNow), Ct);
        var loaded = await store.GetAsync(tenant, user, Ct);

        Assert.NotNull(loaded);
        Assert.Empty(loaded.Values);
    }

    [Fact]
    public async Task UsersAndTenantsAreIsolated()
    {
        var store = RequireStore();
        var tenant = NewId();
        var otherTenant = NewId();
        var user = NewId();
        var otherUser = NewId();

        await store.UpsertAsync(Document(tenant, user, DateTimeOffset.UtcNow, ("theme", "dark")), Ct);
        await store.UpsertAsync(Document(otherTenant, user, DateTimeOffset.UtcNow, ("theme", "light")), Ct);

        Assert.Equal("dark", (await store.GetAsync(tenant, user, Ct))!.Values["theme"]);
        Assert.Equal("light", (await store.GetAsync(otherTenant, user, Ct))!.Values["theme"]);
        Assert.Null(await store.GetAsync(tenant, otherUser, Ct));
    }

    [Fact]
    public async Task IdsAreMatchedWithoutCaseOrSurroundingSpaces()
    {
        var store = RequireStore();
        var tenant = NewId();
        var user = NewId();

        await store.UpsertAsync(Document(tenant, user, DateTimeOffset.UtcNow, ("theme", "dark")), Ct);

        Assert.NotNull(await store.GetAsync($"  {tenant.ToUpperInvariant()} ", user.ToUpperInvariant(), Ct));
    }

    [Fact]
    public async Task BlankIds_AreRefused()
    {
        var store = RequireStore();

        await Assert.ThrowsAsync<ArgumentException>(async () => await store.GetAsync(" ", NewId(), Ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.GetAsync(NewId(), "", Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IUserPreferencesStore RequireStore()
    {
        Assert.SkipWhen(_store is null, "The backing infrastructure for this user preferences store is not available.");
        return _store!;
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static UserPreferences Document(string tenant, string user, DateTimeOffset updatedAt, params (string Key, string Value)[] values)
        => new(tenant, user, values.ToDictionary(pair => pair.Key, pair => pair.Value), updatedAt);
}
