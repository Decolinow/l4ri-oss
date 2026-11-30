using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity.Domain;

public sealed class TenantMembershipStoreTests
{
    [Fact]
    public async Task UpsertAsync_AllowsOneUserAcrossMultipleTenants()
    {
        var store = new InMemoryTenantMembershipStore();
        var cancellationToken = TestContext.Current.CancellationToken;

        await store.UpsertAsync(Membership("user-1", "tenant-a", [LariRoles.Administrator]), cancellationToken);
        await store.UpsertAsync(Membership("user-1", "tenant-b", [LariRoles.Viewer]), cancellationToken);

        var memberships = await store.ListByUserAsync("USER-1", cancellationToken: cancellationToken);

        Assert.Equal(["tenant-a", "tenant-b"], memberships.Select(membership => membership.TenantId));
        Assert.Equal([LariRoles.Administrator], memberships[0].Roles);
        Assert.Equal([LariRoles.Viewer], memberships[1].Roles);
    }

    [Fact]
    public async Task UpsertAsync_UpdatesExistingMembershipWithoutChangingCreatedAt()
    {
        var store = new InMemoryTenantMembershipStore();
        var cancellationToken = TestContext.Current.CancellationToken;
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var first = Membership("user-1", "tenant-a", [LariRoles.Viewer]) with { CreatedAt = createdAt };

        await store.UpsertAsync(first, cancellationToken);
        var updated = await store.UpsertAsync(
            first with
            {
                Roles = [LariRoles.Administrator],
                IsActive = false,
                UpdatedAt = DateTimeOffset.UtcNow
            },
            cancellationToken);

        Assert.Equal(createdAt, updated.CreatedAt);
        Assert.Equal([LariRoles.Administrator], updated.Roles);
        Assert.False((await store.GetAsync("user-1", "tenant-a", cancellationToken))!.IsActive);
    }

    [Fact]
    public async Task ListMethods_ExcludeInactiveByDefault()
    {
        var store = new InMemoryTenantMembershipStore();
        var cancellationToken = TestContext.Current.CancellationToken;
        await store.UpsertAsync(Membership("user-1", "tenant-a", [LariRoles.Viewer]), cancellationToken);
        await store.UpsertAsync(
            Membership("user-2", "tenant-a", [LariRoles.Viewer]) with { IsActive = false },
            cancellationToken);

        Assert.Single(await store.ListByTenantAsync("tenant-a", cancellationToken: cancellationToken));
        Assert.Equal(2, (await store.ListByTenantAsync(
            "tenant-a",
            includeInactive: true,
            cancellationToken: cancellationToken)).Count);
    }

    [Fact]
    public async Task CountByTenant_CountsActiveMembersPerTenantAndNeverLeaksAcrossTenants()
    {
        var store = new InMemoryTenantMembershipStore();
        var cancellationToken = TestContext.Current.CancellationToken;
        await store.UpsertAsync(Membership("user-1", "tenant-a", [LariRoles.Viewer]), cancellationToken);
        await store.UpsertAsync(Membership("user-2", "tenant-a", [LariRoles.Viewer]), cancellationToken);
        await store.UpsertAsync(
            Membership("user-3", "tenant-a", [LariRoles.Viewer]) with { IsActive = false },
            cancellationToken);
        await store.UpsertAsync(Membership("user-1", "tenant-b", [LariRoles.Viewer]), cancellationToken);

        Assert.Equal(2, await store.CountByTenantAsync(" Tenant-A ", cancellationToken: cancellationToken));
        Assert.Equal(3, await store.CountByTenantAsync("tenant-a", includeInactive: true, cancellationToken));
        Assert.Equal(1, await store.CountByTenantAsync("tenant-b", cancellationToken: cancellationToken));
        Assert.Equal(0, await store.CountByTenantAsync("tenant-empty", cancellationToken: cancellationToken));

        var grouped = await store.CountByTenantsAsync(
            ["tenant-a", "tenant-b", "tenant-empty", "TENANT-A"],
            cancellationToken: cancellationToken);
        Assert.Equal(3, grouped.Count);
        Assert.Equal(2, grouped["tenant-a"]);
        Assert.Equal(1, grouped["tenant-b"]);
        Assert.Equal(0, grouped["tenant-empty"]);
        Assert.Empty(await store.CountByTenantsAsync([], cancellationToken: cancellationToken));
    }

    [Fact]
    public async Task DeleteAsync_RemovesOnlySelectedUserTenantPair()
    {
        var store = new InMemoryTenantMembershipStore();
        var cancellationToken = TestContext.Current.CancellationToken;
        await store.UpsertAsync(Membership("user-1", "tenant-a", [LariRoles.Viewer]), cancellationToken);
        await store.UpsertAsync(Membership("user-1", "tenant-b", [LariRoles.Viewer]), cancellationToken);

        Assert.True(await store.DeleteAsync("user-1", "tenant-a", cancellationToken));
        Assert.Null(await store.GetAsync("user-1", "tenant-a", cancellationToken));
        Assert.NotNull(await store.GetAsync("user-1", "tenant-b", cancellationToken));
    }

    private static TenantMembership Membership(
        string userId,
        string tenantId,
        IReadOnlyList<string> roles)
        => new(
            userId,
            tenantId,
            roles,
            [LariPermissions.RunsExecute],
            true,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
}
