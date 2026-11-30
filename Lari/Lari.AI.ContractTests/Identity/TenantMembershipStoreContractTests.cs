using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Identity;

/// <summary>
/// Behavioral contract of the profile-related part of every <see cref="ITenantMembershipStore"/>: the profile ids round-trip
/// (normalized and de-duplicated), and <see cref="ITenantMembershipStore.ListByProfileAsync"/> and
/// <see cref="ITenantMembershipStore.CountByProfileAsync"/> see active and inactive users, a user holding several profiles, the removal of
/// a profile id, and never another tenant's memberships. Every test uses its own tenant ids.
/// </summary>
public abstract class TenantMembershipStoreContractTests : IAsyncLifetime
{
    private ITenantMembershipStore? _store;

    protected abstract Task<ITenantMembershipStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task ProfileIds_RoundTrip_NormalizedAndWithoutDuplicates()
    {
        var store = RequireStore();
        var tenant = NewId();
        var user = NewId();

        await store.UpsertAsync(Membership(user, tenant, true, " Administrator ", "apf_abc", "administrator", ""), Ct);
        var loaded = await store.GetAsync(user, tenant, Ct);

        Assert.NotNull(loaded);
        Assert.Equal(["administrator", "apf_abc"], loaded.ProfileIds);
    }

    [Fact]
    public async Task AMembershipWithoutProfileIds_ReadsBackWithAnEmptyList()
    {
        var store = RequireStore();
        var tenant = NewId();
        var user = NewId();

        await store.UpsertAsync(Membership(user, tenant, true), Ct);

        Assert.Empty((await store.GetAsync(user, tenant, Ct))!.ProfileIds);
    }

    [Fact]
    public async Task ListAndCountByProfile_IncludeInactiveUsersByDefault()
    {
        var store = RequireStore();
        var tenant = NewId();
        var activeUser = NewId();
        var inactiveUser = NewId();
        await store.UpsertAsync(Membership(activeUser, tenant, true, "viewer", "apf_support"), Ct);
        await store.UpsertAsync(Membership(inactiveUser, tenant, false, "apf_support"), Ct);
        await store.UpsertAsync(Membership(NewId(), tenant, true, "viewer"), Ct);

        var all = await store.ListByProfileAsync(tenant, "apf_support", 50, cancellationToken: Ct);
        var activeOnly = await store.ListByProfileAsync(tenant, "apf_support", 50, includeInactive: false, cancellationToken: Ct);

        Assert.Equal(2, all.Count);
        Assert.Equal(2, await store.CountByProfileAsync(tenant, "apf_support", cancellationToken: Ct));
        Assert.Equal([activeUser], activeOnly.Select(membership => membership.UserId));
        Assert.Equal(1, await store.CountByProfileAsync(tenant, "apf_support", includeInactive: false, cancellationToken: Ct));
        Assert.Equal(2, await store.CountByProfileAsync(tenant, "viewer", cancellationToken: Ct));
    }

    [Fact]
    public async Task AUserHoldingSeveralProfiles_IsFoundByEachOfThem()
    {
        var store = RequireStore();
        var tenant = NewId();
        var user = NewId();
        await store.UpsertAsync(Membership(user, tenant, true, "viewer", "apf_one", "apf_two"), Ct);

        Assert.Single(await store.ListByProfileAsync(tenant, "viewer", 10, cancellationToken: Ct));
        Assert.Single(await store.ListByProfileAsync(tenant, "apf_one", 10, cancellationToken: Ct));
        Assert.Single(await store.ListByProfileAsync(tenant, "apf_two", 10, cancellationToken: Ct));
        Assert.Empty(await store.ListByProfileAsync(tenant, "apf_three", 10, cancellationToken: Ct));
        Assert.Equal(0, await store.CountByProfileAsync(tenant, "apf_three", cancellationToken: Ct));
    }

    [Fact]
    public async Task RemovingAProfileId_RemovesTheUserFromTheUsage()
    {
        var store = RequireStore();
        var tenant = NewId();
        var user = NewId();
        await store.UpsertAsync(Membership(user, tenant, true, "apf_one", "apf_two"), Ct);

        await store.UpsertAsync(Membership(user, tenant, true, "apf_two"), Ct);

        Assert.Equal(0, await store.CountByProfileAsync(tenant, "apf_one", cancellationToken: Ct));
        Assert.Equal(1, await store.CountByProfileAsync(tenant, "apf_two", cancellationToken: Ct));
    }

    [Fact]
    public async Task ListAndCountByProfile_NeverSeeAnotherTenant()
    {
        var store = RequireStore();
        var tenant = NewId();
        var otherTenant = NewId();
        var user = NewId();
        await store.UpsertAsync(Membership(user, tenant, true, "apf_shared"), Ct);
        await store.UpsertAsync(Membership(user, otherTenant, true, "apf_shared"), Ct);
        await store.UpsertAsync(Membership(NewId(), otherTenant, true, "apf_shared"), Ct);

        Assert.Equal(1, await store.CountByProfileAsync(tenant, "apf_shared", cancellationToken: Ct));
        Assert.Equal(2, await store.CountByProfileAsync(otherTenant, "apf_shared", cancellationToken: Ct));
        Assert.All(await store.ListByProfileAsync(tenant, "apf_shared", 10, cancellationToken: Ct), membership => Assert.Equal(tenant, membership.TenantId));
    }

    [Fact]
    public async Task ListByProfile_IsOrderedByUserAndBoundedByTake()
    {
        var store = RequireStore();
        var tenant = NewId();
        var users = Enumerable.Range(0, 5).Select(_ => NewId()).Order(StringComparer.Ordinal).ToArray();
        foreach (var user in users.Reverse())
        {
            await store.UpsertAsync(Membership(user, tenant, true, "apf_many"), Ct);
        }

        var firstThree = await store.ListByProfileAsync(tenant, "apf_many", 3, cancellationToken: Ct);

        Assert.Equal(users.Take(3), firstThree.Select(membership => membership.UserId));
        Assert.Equal(5, await store.CountByProfileAsync(tenant, "apf_many", cancellationToken: Ct));
    }

    [Fact]
    public async Task ProfileIdsAreMatchedWithoutCase()
    {
        var store = RequireStore();
        var tenant = NewId();
        await store.UpsertAsync(Membership(NewId(), tenant, true, "apf_abc"), Ct);

        Assert.Equal(1, await store.CountByProfileAsync(tenant, " APF_ABC ", cancellationToken: Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ITenantMembershipStore RequireStore()
    {
        Assert.SkipWhen(_store is null, "The backing infrastructure for this tenant membership store is not available.");
        return _store!;
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static TenantMembership Membership(string user, string tenant, bool active, params string[] profileIds)
        => new(user, tenant, [], [], active, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow) { ProfileIds = profileIds };
}
