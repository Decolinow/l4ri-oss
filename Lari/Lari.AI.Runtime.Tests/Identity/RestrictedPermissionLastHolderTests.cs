using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Tests.Shared;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Identity.Application;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity;

/// <summary>
/// Grant-restricted permissions at call time and at the last holder: the Administrator shortcut of the tool authorization skips a restricted
/// id, and a change that would leave the id without an active holder is refused.
/// </summary>
public sealed class RestrictedPermissionLastHolderTests
{
    private const string Tenant = "acme";
    private const string Restricted = "sample.module.privileged";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Contributor : IPermissionCatalogContributor
    {
        public IReadOnlyList<PermissionContribution> GetPermissions(string tenantId)
            => [new PermissionContribution(Restricted, "Privileged", "Needs separation of duties.", "sample", "Sample") { RestrictedGrant = true }];
    }

    private static ToolDescriptor Tool(params string[] permissions)
        => new("sample_tool", "Sample", []) { RequiredPermissions = permissions };

    private static ToolInvocationContext Context(string userId)
        => new("call-1", "sample_tool", "{}", AgentRunId.Create(), Tenant) { UserId = userId };

    // ------------------------------------------------------------------ tool authorization

    [Fact]
    public async Task AnAdministratorWithoutTheRestrictedIdIsDeniedAndAHolderIsAllowed()
    {
        var access = new AccessFixture();
        await access.SeedAsync(Tenant, "admin", profileIds: [BuiltInAccessProfiles.AdministratorId], cancellationToken: Ct);
        await access.SeedAsync(Tenant, "lead", profileIds: [BuiltInAccessProfiles.AdministratorId], permissions: [Restricted], cancellationToken: Ct);
        var authorization = new DefaultAuthorizationService(access.Resolver, new PermissionCatalogService(contributors: [new Contributor()]));

        var denied = await authorization.AuthorizeToolAsync(Tool(Restricted), Context("admin"), Ct);
        var allowed = await authorization.AuthorizeToolAsync(Tool(Restricted), Context("lead"), Ct);

        Assert.False(denied.IsAllowed);
        Assert.True(allowed.IsAllowed);
    }

    [Fact]
    public async Task AnAdministratorStillPassesAToolWhoseIdsAreNotRestrictedOrWhenThereIsNoCatalogue()
    {
        var access = new AccessFixture();
        await access.SeedAsync(Tenant, "admin", profileIds: [BuiltInAccessProfiles.AdministratorId], cancellationToken: Ct);
        var catalog = new PermissionCatalogService(contributors: [new Contributor()]);

        var plain = await new DefaultAuthorizationService(access.Resolver, catalog).AuthorizeToolAsync(Tool("sample.module.other"), Context("admin"), Ct);
        var withoutCatalog = await new DefaultAuthorizationService(access.Resolver).AuthorizeToolAsync(Tool(Restricted), Context("admin"), Ct);

        Assert.True(plain.IsAllowed);
        Assert.True(withoutCatalog.IsAllowed);
    }

    // ------------------------------------------------------------------ last holder

    private sealed class Fixture
    {
        public InMemoryAccessProfileStore Profiles { get; } = new();
        public InMemoryTenantMembershipStore Memberships { get; } = new();
        public InMemoryUserAccessStore Users { get; } = new();
        public AccessProfileService Service { get; }

        public Fixture()
        {
            Service = new AccessProfileService(
                profiles: Profiles,
                memberships: Memberships,
                users: Users,
                catalog: new PermissionCatalogService(contributors: [new Contributor()]));
        }

        public async Task<AccessProfile> LeadProfileAsync()
        {
            var created = await Service.CreateAsync(Holder(), new AccessProfileInput("Sample lead", "x", [Restricted]), Ct);
            return created.Value!;
        }

        public UserAccessAccount Account(string userId, bool active = true)
            => new(new UserAccessProfile(userId, Tenant, $"{userId}@example.test", userId, [], [], active, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch), "h", "s", 1);

        public async Task<AccessResult<UserAccessChangeResult>> AssignAsync(string userId, bool active, params string[] profileIds)
            => await Service.ApplyUserAccessChangeAsync(new UserAccessChange(Holder(), Tenant, Account(userId), active, profileIds, SelfProtected: false), Ct);
    }

    private static AccessCaller Holder()
        => new("holder", Tenant, new HashSet<string>([LariPermissions.ProfilesManage, LariPermissions.RunsExecute, Restricted], StringComparer.OrdinalIgnoreCase), IsAdministrator: false);

    [Fact]
    public async Task TheLastHolderCannotLoseTheProfileOrBeDeactivatedButASecondHolderCan()
    {
        var fixture = new Fixture();
        var lead = await fixture.LeadProfileAsync();
        Assert.True((await fixture.AssignAsync("u1", true, lead.Id)).Succeeded);

        var removal = await fixture.AssignAsync("u1", true, "viewer");
        var deactivation = await fixture.AssignAsync("u1", false, lead.Id);

        Assert.Equal("last_restricted_holder", removal.Failure!.Code);
        Assert.Equal(409, removal.Failure.Status);
        Assert.Equal("last_restricted_holder", deactivation.Failure!.Code);

        Assert.True((await fixture.AssignAsync("u2", true, lead.Id)).Succeeded);
        Assert.True((await fixture.AssignAsync("u1", true, "viewer")).Succeeded);
        var second = await fixture.AssignAsync("u2", true, "viewer");
        Assert.Equal("last_restricted_holder", second.Failure!.Code);
    }

    [Fact]
    public async Task RemovingTheRestrictedPermissionFromTheProfileOfTheLastHolderIsRefused()
    {
        var fixture = new Fixture();
        var lead = await fixture.LeadProfileAsync();
        await fixture.AssignAsync("u1", true, lead.Id);

        var refused = await fixture.Service.UpdateAsync(Holder(), lead.Id, new AccessProfileInput("Sample lead", "x", [LariPermissions.RunsExecute], lead.Version), Ct);
        var renamed = await fixture.Service.UpdateAsync(Holder(), lead.Id, new AccessProfileInput("Sample lead 2", "x", [Restricted], lead.Version), Ct);

        Assert.Equal("last_restricted_holder", refused.Failure!.Code);
        Assert.True(renamed.Succeeded);
    }

    [Fact]
    public async Task APermissionWithoutAnyHolderDoesNotBlockAProfileEdit()
    {
        var fixture = new Fixture();
        var lead = await fixture.LeadProfileAsync();

        var result = await fixture.Service.UpdateAsync(Holder(), lead.Id, new AccessProfileInput("Sample lead", "x", [LariPermissions.RunsExecute], lead.Version), Ct);

        Assert.True(result.Succeeded);
    }
}
