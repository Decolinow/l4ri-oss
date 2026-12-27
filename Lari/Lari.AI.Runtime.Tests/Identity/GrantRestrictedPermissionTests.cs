using System.Text.Json;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Application;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity;

/// <summary>
/// Grant-restricted permissions: a catalogue contributor declares a permission that only a caller who holds it can grant, an Administrator
/// included. Covers the catalogue, the grant rule, the profile and assignment paths of <see cref="AccessProfileService"/>, the audit trail
/// and the bootstrap profile.
/// </summary>
public sealed class GrantRestrictedPermissionTests
{
    private const string Tenant = "acme";
    private const string Restricted = "sample.module.privileged";
    private const string Plain = "sample.module.review";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Contributor(params PermissionContribution[] contributions) : IPermissionCatalogContributor
    {
        public IReadOnlyList<PermissionContribution> GetPermissions(string tenantId) => contributions;
    }

    private sealed class Throwing : IPermissionCatalogContributor
    {
        public IReadOnlyList<PermissionContribution> GetPermissions(string tenantId) => throw new InvalidOperationException("faulty module");
    }

    private static readonly PermissionContribution RestrictedEntry = new(Restricted, "Privileged sample operations", "Needs separation of duties.", "sample", "Sample") { RestrictedGrant = true };
    private static readonly PermissionContribution PlainEntry = new(Plain, "Review sample cases", "Ordinary permission.", "sample", "Sample");

    private static AccessCaller Administrator()
        => new("admin-1", Tenant, LariPermissionCatalog.TenantLevelIds.ToHashSet(StringComparer.OrdinalIgnoreCase), IsAdministrator: true);

    private static AccessCaller Holder()
        => new(
            "holder-1",
            Tenant,
            new HashSet<string>([LariPermissions.ProfilesManage, Restricted, Plain], StringComparer.OrdinalIgnoreCase),
            IsAdministrator: false);

    private sealed record Harness(AccessProfileService Service, PermissionCatalogService Catalog, InMemorySecurityAuditStore Audit, InMemoryAccessProfileStore Profiles);

    private static Harness CreateHarness(params IPermissionCatalogContributor[] contributors)
    {
        var catalog = new PermissionCatalogService(contributors: contributors);
        var audit = new InMemorySecurityAuditStore();
        var profiles = new InMemoryAccessProfileStore();
        return new Harness(new AccessProfileService(profiles: profiles, catalog: catalog, audit: audit), catalog, audit, profiles);
    }

    private static Harness Default() => CreateHarness(new Contributor(RestrictedEntry, PlainEntry));

    private static async Task<IReadOnlyList<SecurityAuditEntry>> AuditAsync(Harness harness, SecurityAuditAction action)
        => (await harness.Audit.ListAsync(Tenant, null, 100, Ct)).Where(entry => entry.Action == action).ToArray();

    // ------------------------------------------------------------------ contract and catalogue

    [Fact]
    public void ContributionsAndEntriesAreNotRestrictedByDefault()
    {
        Assert.False(PlainEntry.RestrictedGrant);
        Assert.False(new PermissionCatalogEntry("a.b", "modules", "A", "A", PermissionSources.Module, false, []).RestrictedGrant);
        Assert.True(RestrictedEntry.RestrictedGrant);
    }

    [Fact]
    public async Task TheCatalogueCarriesTheFlagOfTheContribution()
    {
        var snapshot = await Default().Catalog.GetAsync(Tenant, Ct);

        Assert.True(snapshot.IsRestrictedGrant(Restricted));
        Assert.True(snapshot.IsRestrictedGrant(Restricted.ToUpperInvariant()));
        Assert.False(snapshot.IsRestrictedGrant(Plain));
        Assert.False(snapshot.IsRestrictedGrant(LariPermissions.AuditRead));
        Assert.True(snapshot.ContainsTenantLevel(Restricted));
        var entry = snapshot.Areas.SelectMany(area => area.Permissions).Single(item => item.Id == Restricted);
        Assert.Equal(PermissionSources.Module, entry.Source);
    }

    [Fact]
    public async Task AnyContributorCanRestrictAnIdWhateverTheOrder()
    {
        var plainFirst = CreateHarness(new Contributor(new PermissionContribution(Restricted, "Plain", "Plain.")), new Contributor(RestrictedEntry));
        var restrictedFirst = CreateHarness(new Contributor(RestrictedEntry), new Contributor(new PermissionContribution(Restricted, "Plain", "Plain.")));

        Assert.True((await plainFirst.Catalog.GetAsync(Tenant, Ct)).IsRestrictedGrant(Restricted));
        Assert.True((await restrictedFirst.Catalog.GetAsync(Tenant, Ct)).IsRestrictedGrant(Restricted));
    }

    [Fact]
    public async Task AContributorCannotRestrictAPlatformIdAndAFaultyOneDoesNotHideTheOthers()
    {
        var harness = CreateHarness(
            new Throwing(),
            new Contributor(
                new PermissionContribution(LariPermissions.SecretsManage, "Secrets", "Platform id.") { RestrictedGrant = true },
                RestrictedEntry));

        var snapshot = await harness.Catalog.GetAsync(Tenant, Ct);

        Assert.False(snapshot.IsRestrictedGrant(LariPermissions.SecretsManage));
        Assert.True(snapshot.IsRestrictedGrant(Restricted));
    }

    [Fact]
    public void TheBuiltInAdministratorProfileNeverContainsAModulePermission()
    {
        Assert.All(BuiltInAccessProfiles.Administrator.Permissions, permission => Assert.StartsWith("lari.", permission, StringComparison.Ordinal));
        Assert.DoesNotContain(Restricted, BuiltInAccessProfiles.Administrator.Permissions);
    }

    [Fact]
    public async Task TheAdministratorProfileAsShownAndClonedListsModulePermissionsButNotRestrictedOnes()
    {
        var harness = Default();

        var shown = (await harness.Service.GetAsync(Tenant, BuiltInAccessProfiles.AdministratorId, Ct)).Value!.Profile;
        var clone = (await harness.Service.CloneAsync(Administrator(), BuiltInAccessProfiles.AdministratorId, "Copy", Ct)).Value!;

        Assert.Contains(Plain, shown.Permissions);
        Assert.DoesNotContain(Restricted, shown.Permissions);
        Assert.Contains(Plain, clone.Profile.Permissions);
        Assert.DoesNotContain(Restricted, clone.Profile.Permissions);
    }

    // ------------------------------------------------------------------ the rule

    [Fact]
    public async Task TheAdministratorShortcutDoesNotApplyToARestrictedPermission()
    {
        var snapshot = await Default().Catalog.GetAsync(Tenant, Ct);
        var administrator = Administrator();

        Assert.Equal(GrantRefusalReasons.RestrictedGrant, AccessGrantRules.RefusalReason(administrator, Restricted, snapshot));
        Assert.Null(AccessGrantRules.RefusalReason(administrator, Plain, snapshot));
        Assert.Null(AccessGrantRules.RefusalReason(administrator, "mail.send", snapshot));
        Assert.Null(AccessGrantRules.RefusalReason(Holder(), Restricted, snapshot));
    }

    [Fact]
    public async Task ACallerThatIsNotAnAdministratorIsRefusedWithNotHeldAndAPlatformIdIsNeverGrantedByTheShortcut()
    {
        var snapshot = await Default().Catalog.GetAsync(Tenant, Ct);
        var manager = new AccessCaller("m", Tenant, new HashSet<string>([LariPermissions.ProfilesManage], StringComparer.OrdinalIgnoreCase), IsAdministrator: false);

        Assert.Equal(GrantRefusalReasons.NotHeld, AccessGrantRules.RefusalReason(manager, Plain, snapshot));
        Assert.Equal(GrantRefusalReasons.NotHeld, AccessGrantRules.RefusalReason(manager, LariPermissions.SecretsManage, snapshot));
        var withoutAudit = new AccessCaller("a", Tenant, new HashSet<string>(StringComparer.OrdinalIgnoreCase), IsAdministrator: true);
        Assert.Equal(GrantRefusalReasons.NotHeld, AccessGrantRules.RefusalReason(withoutAudit, LariPermissions.AuditRead, snapshot));
    }

    [Fact]
    public async Task AnIdThatTheTenantDoesNotSeeInTheCatalogueIsNotRestrictedThere()
    {
        // The documented fail-open case: a module disabled for the tenant (or a contributor that throws) does not list the id.
        var snapshot = await CreateHarness(new Throwing()).Catalog.GetAsync(Tenant, Ct);

        Assert.Null(AccessGrantRules.RefusalReason(Administrator(), Restricted, snapshot));
    }

    // ------------------------------------------------------------------ profile routes

    [Fact]
    public async Task AnAdministratorCannotCreateAProfileWithARestrictedPermissionAndTheRefusalIsAudited()
    {
        var harness = Default();

        var result = await harness.Service.CreateAsync(Administrator(), new AccessProfileInput("Sample lead", "x", [Plain, Restricted]), Ct);

        Assert.False(result.Succeeded);
        Assert.Equal(403, result.Failure!.Status);
        Assert.Equal("grant_not_allowed", result.Failure.Code);
        Assert.Contains(Restricted, result.Failure.Message, StringComparison.Ordinal);
        Assert.Contains("grant-restricted", result.Failure.Message, StringComparison.Ordinal);
        Assert.Equal("restricted_grant", Reason(result.Failure));
        var refused = Assert.Single(await AuditAsync(harness, SecurityAuditAction.AccessGrantRefused));
        using var detail = JsonDocument.Parse(refused.Detail);
        Assert.Equal(Restricted, detail.RootElement.GetProperty("permission").GetString());
        Assert.Equal("restricted_grant", detail.RootElement.GetProperty("reason").GetString());
        Assert.Equal("admin-1", refused.UserId);
        Assert.Empty(await harness.Profiles.ListAsync(Tenant, Ct));
    }

    [Fact]
    public async Task AHolderCreatesAndEditsAProfileWithTheRestrictedPermissionAndTheGrantIsAudited()
    {
        var harness = Default();

        var created = await harness.Service.CreateAsync(Holder(), new AccessProfileInput("Sample lead", "x", [Restricted]), Ct);

        Assert.True(created.Succeeded);
        var createdEntry = Assert.Single(await AuditAsync(harness, SecurityAuditAction.AccessProfileCreated));
        using (var detail = JsonDocument.Parse(createdEntry.Detail))
        {
            Assert.Equal([Restricted], detail.RootElement.GetProperty("restrictedGranted").EnumerateArray().Select(item => item.GetString()).ToArray());
        }

        var updated = await harness.Service.UpdateAsync(Holder(), created.Value!.Id, new AccessProfileInput("Sample lead", "y", [Restricted, Plain], created.Value.Version), Ct);
        Assert.True(updated.Succeeded);
        Assert.Empty(await AuditAsync(harness, SecurityAuditAction.AccessGrantRefused));
    }

    [Fact]
    public async Task AnAdministratorCannotAddARestrictedPermissionToAnExistingProfile()
    {
        var harness = Default();
        var created = await harness.Service.CreateAsync(Administrator(), new AccessProfileInput("Sample reviewers", "x", [Plain]), Ct);

        var result = await harness.Service.UpdateAsync(Administrator(), created.Value!.Id, new AccessProfileInput("Sample reviewers", "x", [Plain, Restricted], created.Value.Version), Ct);

        Assert.Equal("grant_not_allowed", result.Failure!.Code);
        Assert.Equal("restricted_grant", Reason(result.Failure));
        Assert.Single(await AuditAsync(harness, SecurityAuditAction.AccessGrantRefused));
    }

    [Fact]
    public async Task AnAdministratorCannotEditOrDeleteAProfileThatHoldsTheRestrictedPermissionButCanCloneItWithoutIt()
    {
        var harness = Default();
        var created = await harness.Service.CreateAsync(Holder(), new AccessProfileInput("Sample lead", "x", [Plain, Restricted]), Ct);
        var profile = created.Value!;

        var edit = await harness.Service.UpdateAsync(Administrator(), profile.Id, new AccessProfileInput("Sample lead", "x", [Plain], profile.Version), Ct);
        var delete = await harness.Service.DeleteAsync(Administrator(), profile.Id, Ct);
        var clone = await harness.Service.CloneAsync(Administrator(), profile.Id, "Sample copy", Ct);

        Assert.Equal("profile_more_powerful", edit.Failure!.Code);
        Assert.Equal("restricted_grant", Reason(edit.Failure));
        Assert.Equal("profile_more_powerful", delete.Failure!.Code);
        Assert.True(clone.Succeeded);
        Assert.Equal([Restricted], clone.Value!.DroppedPermissions);
        Assert.Equal([Plain], clone.Value.Profile.Permissions);
        Assert.Equal(2, (await AuditAsync(harness, SecurityAuditAction.AccessGrantRefused)).Count);

        var holderClone = await harness.Service.CloneAsync(Holder(), profile.Id, "Holder copy", Ct);
        Assert.Empty(holderClone.Value!.DroppedPermissions);
        Assert.Contains(Restricted, holderClone.Value.Profile.Permissions);
    }

    // ------------------------------------------------------------------ assignment

    [Fact]
    public async Task AnAdministratorCannotAssignAProfileThatContainsTheRestrictedPermissionAndAHolderCan()
    {
        var harness = Default();
        var created = await harness.Service.CreateAsync(Holder(), new AccessProfileInput("Sample lead", "x", [Restricted]), Ct);
        var id = created.Value!.Id;

        var refused = await harness.Service.ValidateAssignmentAsync(Administrator(), Tenant, ["viewer"], ["viewer", id], Ct);
        var allowed = await harness.Service.ValidateAssignmentAsync(Holder(), Tenant, ["viewer"], ["viewer", id], Ct);
        var unchanged = await harness.Service.ValidateAssignmentAsync(Administrator(), Tenant, ["viewer", id], ["viewer", id], Ct);
        var removal = await harness.Service.ValidateAssignmentAsync(Administrator(), Tenant, ["viewer", id], ["viewer"], Ct);

        Assert.Equal("grant_not_allowed", refused!.Code);
        Assert.Equal(403, refused.Status);
        Assert.Contains("grant-restricted", refused.Message, StringComparison.Ordinal);
        Assert.Equal("restricted_grant", Reason(refused));
        Assert.Null(allowed);
        Assert.Null(unchanged);
        Assert.Null(removal);
        var entry = Assert.Single(await AuditAsync(harness, SecurityAuditAction.AccessGrantRefused));
        using var detail = JsonDocument.Parse(entry.Detail);
        Assert.Equal(id, detail.RootElement.GetProperty("profileId").GetString());
        Assert.Equal("restricted_grant", detail.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ARegistrationDefaultThatContainsTheRestrictedPermissionIsRefusedToAnAdministrator()
    {
        var harness = Default();
        var created = await harness.Service.CreateAsync(Holder(), new AccessProfileInput("Sample lead", "x", [Restricted]), Ct);

        var refused = await harness.Service.ValidateRegistrationDefaultsAsync(Administrator(), ["viewer"], [created.Value!.Id], Ct);
        var allowed = await harness.Service.ValidateRegistrationDefaultsAsync(Holder(), ["viewer"], [created.Value.Id], Ct);

        Assert.Equal("grant_not_allowed", refused!.Code);
        Assert.Null(allowed);
    }

    [Fact]
    public async Task ASeparateTenantThatDoesNotSeeTheRestrictedIdKeepsTheOldRule()
    {
        // Pins the fail-open case through the service: the catalogue of this tenant has no contributor.
        var harness = CreateHarness();
        var profiles = harness.Profiles;
        await profiles.CreateAsync(
            new AccessProfile("apf_00000000000000000000000001", Tenant, "Legacy", "legacy", "x", [Restricted], false, 1, DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch, null),
            Ct);

        var assignment = await harness.Service.ValidateAssignmentAsync(Administrator(), Tenant, [], ["apf_00000000000000000000000001"], Ct);

        Assert.Null(assignment);
    }

    // ------------------------------------------------------------------ bootstrap

    [Theory]
    [InlineData("sample.module.privileged", true)]
    [InlineData("lari.audit.read", false)]
    [InlineData("lari.tenants.manage", false)]
    [InlineData("Not A Valid Id", false)]
    public void BootstrapPermissionsAreCheckedForShapeOnly(string permission, bool accepted)
    {
        var failure = AccessProfileService.ValidateBootstrapPermissions([permission]);

        Assert.Equal(accepted, failure is null);
        if (!accepted)
        {
            Assert.Equal("invalid_bootstrap_permission", failure!.Code);
        }
    }

    [Fact]
    public async Task TheBootstrapProfileHoldsTheConfiguredIdsWithoutTheCatalogueAndIsAuditedOnce()
    {
        // No contributor at all: the module may not be enabled yet when the first administrator is created.
        var harness = CreateHarness();

        var first = await harness.Service.EnsureBootstrapProfileAsync(Tenant, [Restricted], Ct);
        var again = await harness.Service.EnsureBootstrapProfileAsync(Tenant, [Restricted], Ct);

        Assert.True(first.Succeeded);
        Assert.Equal(AccessProfileService.BootstrapProfileName, first.Value!.Name);
        Assert.False(first.Value.BuiltIn);
        Assert.Equal([Restricted], first.Value.Permissions);
        Assert.Equal(first.Value.Id, again.Value!.Id);
        var entry = Assert.Single(await AuditAsync(harness, SecurityAuditAction.AccessProfileCreated));
        Assert.Equal("system", entry.UserId);
        using var detail = JsonDocument.Parse(entry.Detail);
        Assert.True(detail.RootElement.GetProperty("bootstrap").GetBoolean());
    }

    private static string? Reason(AccessFailure failure)
    {
        using var element = JsonDocument.Parse(JsonSerializer.Serialize(failure.Details, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return element.RootElement.GetProperty("reason").GetString();
    }
}
