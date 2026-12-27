using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Application;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity;

/// <summary>An account cannot be activated while its data is being erased.</summary>
public sealed class UserErasureGuardTests
{
    private const string Tenant = "tenant-a";

    private readonly InMemoryUserAccessStore _users = new();
    private readonly AccessProfileService _service;

    public UserErasureGuardTests()
        => _service = new AccessProfileService(
            profiles: new InMemoryAccessProfileStore(),
            memberships: new InMemoryTenantMembershipStore(),
            users: _users);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AccessCaller Admin()
        => new("admin", Tenant, new HashSet<string>([LariPermissions.ProfilesManage], StringComparer.OrdinalIgnoreCase), IsAdministrator: true);

    private static UserAccessAccount Account(bool active)
        => new(new UserAccessProfile("u1", Tenant, "u1@example.test", "u1", [], [], active, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch), "h", "s", 1);

    private ValueTask<AccessResult<UserAccessChangeResult>> SetActiveAsync(bool active)
        => _service.ApplyUserAccessChangeAsync(new UserAccessChange(Admin(), Tenant, Account(active), active, [], SelfProtected: false), Ct);

    [Fact]
    public async Task ActivationAndASecondErasureAreRefusedUntilTheErasureEnds()
    {
        await _users.UpsertAsync(Account(active: false), Ct);
        var erasure = await _service.BeginUserErasureAsync(Admin(), Tenant, "u1", Ct);
        Assert.True(erasure.Succeeded);

        var activation = await SetActiveAsync(true);
        var second = await _service.BeginUserErasureAsync(Admin(), Tenant, "u1", Ct);

        Assert.Equal("user_erasure_in_progress", activation.Failure!.Code);
        Assert.Equal(409, activation.Failure.Status);
        Assert.Equal("user_erasure_in_progress", second.Failure!.Code);
        Assert.False((await _users.GetByIdAsync(Tenant, "u1", Ct))!.Profile.IsActive);

        await erasure.Value!.DisposeAsync();

        Assert.True((await SetActiveAsync(true)).Succeeded);
    }

    [Fact]
    public async Task AnActiveUserCannotStartAnErasure()
    {
        await _users.UpsertAsync(Account(active: true), Ct);

        var erasure = await _service.BeginUserErasureAsync(Admin(), Tenant, "u1", Ct);

        Assert.Equal("user_active", erasure.Failure!.Code);
    }
}
