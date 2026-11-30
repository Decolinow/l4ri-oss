using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Tests.Shared;
using Xunit;

namespace Lari.AI.Runtime.Tests.Security.Domain;

public sealed class StoreEffectiveAccessResolverTests
{
    private const string Tenant = "tenant-1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheAccessIsTheUnionOfTheProfilesAndTheRolesAreOnlyTheBuiltInNames()
    {
        var access = new AccessFixture();
        await access.SeedAsync(Tenant, "u1", ["viewer", "operator"], [LariPermissions.AuditRead], cancellationToken: Ct);

        var effective = await access.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.NotNull(effective);
        Assert.Equal(["Operator", "Viewer"], effective!.Roles.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(3, effective.ProfileIds.Count);
        Assert.Contains(LariPermissions.AuditRead, effective.Permissions);
        Assert.Contains(LariPermissions.ToolsPrivileged, effective.Permissions);
        Assert.Contains(LariPermissions.RunsExecute, effective.Permissions);
        Assert.Equal(effective.Permissions.Distinct().Count(), effective.Permissions.Count);
        Assert.Contains(effective.Profiles, profile => !profile.BuiltIn);
        Assert.False(effective.IsAdministrator);
    }

    [Fact]
    public async Task ACustomProfileNamedLikeABuiltInRoleNeverEmitsARole()
    {
        var access = new AccessFixture();
        await access.SeedAsync(Tenant, "u1", permissions: [LariPermissions.RunsExecute], cancellationToken: Ct);

        var effective = await access.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.Empty(effective!.Roles);
        Assert.False(effective.IsAdministrator);
    }

    [Fact]
    public async Task AnInactiveAccountOrMembershipOrAMissingUserResolvesToNull()
    {
        var access = new AccessFixture();
        await access.SeedAsync(Tenant, "inactive", ["viewer"], isActive: false, cancellationToken: Ct);

        Assert.Null(await access.Resolver.ResolveAsync(Tenant, "inactive", Ct));
        Assert.Null(await access.Resolver.ResolveAsync(Tenant, "nobody", Ct));
        Assert.Null(await access.Resolver.ResolveAsync(Tenant, "", Ct));
        Assert.Null(await access.Resolver.ResolveAsync("", "inactive", Ct));
    }

    [Fact]
    public async Task AUserOfAnotherTenantHasNoAccessHere()
    {
        var access = new AccessFixture();
        await access.SeedAsync("tenant-a", "u1", ["administrator"], cancellationToken: Ct);

        Assert.Null(await access.Resolver.ResolveAsync("tenant-b", "u1", Ct));
        Assert.True((await access.Resolver.ResolveAsync("TENANT-A", "u1", Ct))!.IsAdministrator);
    }

    [Fact]
    public async Task OnlyTheHostLevelGrantsOfTheMembershipCountAndAnythingElseStoredThereIsIgnored()
    {
        var access = new AccessFixture();
        var account = await access.SeedAsync(Tenant, "u1", ["viewer"], cancellationToken: Ct);
        var membership = (await access.Memberships.GetAsync("u1", Tenant, Ct))!;
        await access.Memberships.UpsertAsync(
            membership with { Permissions = [LariPermissions.TenantsManage, LariPermissions.AuditRead, "mail.send"] },
            Ct);

        var effective = await access.Resolver.ResolveAsync(Tenant, account.Profile.UserId, Ct);

        Assert.Contains(LariPermissions.TenantsManage, effective!.Permissions);
        Assert.DoesNotContain(LariPermissions.AuditRead, effective.Permissions);
        Assert.DoesNotContain("mail.send", effective.Permissions);
    }

    [Fact]
    public async Task AProfileThatNoLongerResolvesContributesNothingAndIsCounted()
    {
        var access = new AccessFixture();
        await access.SeedAsync(Tenant, "u1", ["viewer", "apf_00000000000000000000000000"], cancellationToken: Ct);

        var effective = await access.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.Equal(["viewer"], effective!.ProfileIds);
        Assert.Equal([LariPermissions.RunsExecute], effective.Permissions);
    }

    [Fact]
    public async Task ChangingAProfileDefinitionAppliesToTheNextResolution()
    {
        var access = new AccessFixture();
        await access.SeedAsync(Tenant, "u1", permissions: [LariPermissions.AuditRead], cancellationToken: Ct);
        Assert.Contains(LariPermissions.AuditRead, (await access.Resolver.ResolveAsync(Tenant, "u1", Ct))!.Permissions);

        var profile = (await access.Profiles.ListAsync(Tenant, Ct)).Single();
        await access.Profiles.ReplaceAsync(profile with { Permissions = [LariPermissions.UsageRead] }, profile.Version, Ct);

        var after = (await access.Resolver.ResolveAsync(Tenant, "u1", Ct))!;
        Assert.DoesNotContain(LariPermissions.AuditRead, after.Permissions);
        Assert.Contains(LariPermissions.UsageRead, after.Permissions);
    }
}
