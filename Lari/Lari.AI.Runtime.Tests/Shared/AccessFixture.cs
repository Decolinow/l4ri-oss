using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;

namespace Lari.AI.Runtime.Tests.Shared;

/// <summary>
/// In-memory identity stores for tests that need a user with a given access. A user holds access profile ids (the built-in ones by id, for
/// example <c>developer</c>), and <c>permissions</c> are put in a custom profile created for the user, so a test can state "this user may
/// run tools" without naming a built-in profile.
/// </summary>
internal sealed class AccessFixture
{
    public InMemoryUserAccessStore Users { get; } = new();

    public InMemoryTenantMembershipStore Memberships { get; } = new();

    public InMemoryAccessProfileStore Profiles { get; } = new();

    public StoreEffectiveAccessResolver Resolver => new(Users, Memberships, Profiles);

    public async Task<UserAccessAccount> SeedAsync(
        string tenantId,
        string userId,
        IEnumerable<string>? profileIds = null,
        IEnumerable<string>? permissions = null,
        bool isActive = true,
        string? email = null,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var ids = (profileIds ?? []).Select(AccessProfileRules.NormalizeId).ToList();
        var granted = AccessProfileRules.NormalizePermissions(permissions);
        if (granted.Count > 0)
        {
            var name = $"Test profile {Guid.NewGuid():N}"[..24];
            var created = await Profiles.CreateAsync(
                new AccessProfile(
                    AccessProfileRules.NewCustomId(),
                    tenantId.Trim().ToLowerInvariant(),
                    name,
                    AccessProfileRules.NameKey(name),
                    string.Empty,
                    granted,
                    BuiltIn: false,
                    Version: 1,
                    now,
                    "test",
                    now,
                    "test"),
                cancellationToken);
            ids.Add(created.Profile!.Id);
        }

        var account = new UserAccessAccount(
            new UserAccessProfile(userId, tenantId, email ?? $"{userId}@example.test", userId, [], [], isActive, now, now),
            "hash",
            "salt",
            1);
        await Users.UpsertAsync(account, cancellationToken);
        await Memberships.UpsertAsync(
            new TenantMembership(userId, tenantId, [], [], isActive, now, now) { ProfileIds = ids },
            cancellationToken);
        return account;
    }
}
