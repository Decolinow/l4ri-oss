using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Application;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Shared;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity.Application;

/// <summary>
/// Regression tests of the access-profile security review: a profile manager cannot act on a user who is more powerful than they are
/// (M1), governance permissions cannot be registration defaults (M2), a user access change is versioned and never overwrites the password
/// or MFA material (M4), the audit entry of a committed change is retried and never turns the success into a failure (L2), and the
/// invalidation after a write does not depend on the request token (L3).
/// </summary>
public sealed class AccessSecurityRulesTests
{
    private const string Tenant = "tenant-1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AccessCaller Caller(string userId, IEnumerable<string> permissions, bool administrator = false)
        => new(userId, Tenant, new HashSet<string>(permissions, StringComparer.Ordinal), administrator);

    private static AccessCaller AdministratorCaller(string userId = "root")
        => Caller(userId, BuiltInAccessProfiles.Administrator.Permissions, administrator: true);

    private static (AccessProfileService Service, AccessFixture Db) Create(
        ISecurityAuditStore? audit = null,
        ISystemSettingsStore? settings = null,
        IAccessInvalidator? invalidator = null)
    {
        var db = new AccessFixture();
        var service = new AccessProfileService(
            db.Profiles,
            db.Memberships,
            db.Users,
            settings,
            audit: audit,
            invalidator: invalidator,
            auditRetryDelay: TimeSpan.Zero);
        return (service, db);
    }

    // ---- M1: the target of a change must not exceed the caller ----

    [Fact]
    public async Task AProfileManagerCannotDeactivateAnAdministrator()
    {
        var (service, db) = Create();
        var target = await db.SeedAsync(Tenant, "target", ["administrator"], cancellationToken: Ct);
        await db.SeedAsync(Tenant, "other-admin", ["administrator"], cancellationToken: Ct);
        var caller = Caller("helper", [LariPermissions.ProfilesManage]);

        var result = await service.ApplyUserAccessChangeAsync(new UserAccessChange(caller, Tenant, target, IsActive: false, ["administrator"]), Ct);

        Assert.False(result.Succeeded);
        Assert.Equal(403, result.Failure!.Status);
        Assert.Equal("profile_more_powerful", result.Failure.Code);
        Assert.True((await db.Memberships.GetAsync("target", Tenant, Ct))!.IsActive);
    }

    [Fact]
    public async Task AProfileManagerCannotRemoveAProfileTheyDoNotHoldFromAUser()
    {
        var (service, db) = Create();
        var target = await db.SeedAsync(Tenant, "target", ["administrator", "viewer"], cancellationToken: Ct);
        await db.SeedAsync(Tenant, "other-admin", ["administrator"], cancellationToken: Ct);
        var caller = Caller("helper", BuiltInAccessProfiles.Viewer.Permissions.Append(LariPermissions.ProfilesManage));

        var result = await service.ApplyUserAccessChangeAsync(new UserAccessChange(caller, Tenant, target, IsActive: true, ["viewer"]), Ct);

        Assert.Equal("profile_more_powerful", result.Failure!.Code);
        Assert.Contains("administrator", (await db.Memberships.GetAsync("target", Tenant, Ct))!.ProfileIds);
    }

    [Fact]
    public async Task AProfileManagerMayDeactivateAUserWhoseAccessTheyHold()
    {
        var (service, db) = Create();
        var target = await db.SeedAsync(Tenant, "target", ["viewer"], cancellationToken: Ct);
        var caller = Caller("helper", BuiltInAccessProfiles.Viewer.Permissions.Append(LariPermissions.ProfilesManage));

        var result = await service.ApplyUserAccessChangeAsync(new UserAccessChange(caller, Tenant, target, IsActive: false, ["viewer"]), Ct);

        Assert.True(result.Succeeded, result.Failure?.Message);
        Assert.False((await db.Memberships.GetAsync("target", Tenant, Ct))!.IsActive);
    }

    [Fact]
    public async Task TheLastAdministratorStaysProtectedForAnAdministrator()
    {
        var (service, db) = Create();
        var target = await db.SeedAsync(Tenant, "only-admin", ["administrator"], cancellationToken: Ct);

        var result = await service.ApplyUserAccessChangeAsync(
            new UserAccessChange(AdministratorCaller(), Tenant, target, IsActive: false, ["administrator"], SelfProtected: false),
            Ct);

        Assert.False(result.Succeeded);
        Assert.NotEqual("profile_more_powerful", result.Failure!.Code);
    }

    // ---- M4: version and partial write ----

    [Fact]
    public async Task AStaleVersionIsRefusedWithTheCurrentOne()
    {
        var (service, db) = Create();
        var target = await db.SeedAsync(Tenant, "target", ["viewer"], cancellationToken: Ct);
        var current = UserAccessVersion.Of(await db.Memberships.GetAsync("target", Tenant, Ct));

        var result = await service.ApplyUserAccessChangeAsync(
            new UserAccessChange(AdministratorCaller(), Tenant, target, IsActive: false, ["viewer"], ExpectedVersion: current - 1),
            Ct);

        Assert.Equal(409, result.Failure!.Status);
        Assert.Equal("version_conflict", result.Failure.Code);
        Assert.True((await db.Memberships.GetAsync("target", Tenant, Ct))!.IsActive);
    }

    [Fact]
    public async Task TheCurrentVersionIsAcceptedAndTheNextOneDiffers()
    {
        var (service, db) = Create();
        var target = await db.SeedAsync(Tenant, "target", ["viewer"], cancellationToken: Ct);
        var current = UserAccessVersion.Of(await db.Memberships.GetAsync("target", Tenant, Ct));

        var result = await service.ApplyUserAccessChangeAsync(
            new UserAccessChange(AdministratorCaller(), Tenant, target, IsActive: true, ["viewer", "operator"], ExpectedVersion: current),
            Ct);

        Assert.True(result.Succeeded, result.Failure?.Message);
        Assert.NotEqual(current, UserAccessVersion.Of(await db.Memberships.GetAsync("target", Tenant, Ct)));
    }

    [Fact]
    public async Task AnAccessChangeNeverOverwritesThePasswordOrMfaChangedMeanwhile()
    {
        var (service, db) = Create();
        var staleRead = await db.SeedAsync(Tenant, "target", ["viewer"], cancellationToken: Ct);

        // Another request changes the password and enables MFA after the admin screen read the user.
        await db.Users.UpsertAsync(staleRead with { PasswordHash = "new-hash", PasswordSalt = "new-salt", MfaEnabled = true }, Ct);

        var result = await service.ApplyUserAccessChangeAsync(
            new UserAccessChange(AdministratorCaller(), Tenant, staleRead, IsActive: false, ["viewer"]),
            Ct);

        Assert.True(result.Succeeded, result.Failure?.Message);
        var stored = (await db.Users.GetByIdAsync(Tenant, "target", Ct))!;
        Assert.Equal("new-hash", stored.PasswordHash);
        Assert.Equal("new-salt", stored.PasswordSalt);
        Assert.True(stored.MfaEnabled);
        Assert.False(stored.Profile.IsActive);
    }

    // ---- M2: governance permissions are not registration defaults ----

    [Fact]
    public async Task AProfileWithAGovernancePermissionCannotBeARegistrationDefault()
    {
        var (service, _) = Create();
        var admin = AdministratorCaller();
        var risky = (await service.CreateAsync(admin, new AccessProfileInput("Risky starter", "", [LariPermissions.RunsExecute, LariPermissions.AgentsManage]), Ct)).Value!;
        var safe = (await service.CreateAsync(admin, new AccessProfileInput("Safe starter", "", [LariPermissions.RunsExecute]), Ct)).Value!;

        var refused = await service.ValidateRegistrationDefaultsAsync(admin, [], [risky.Id], Ct);
        var allowed = await service.ValidateRegistrationDefaultsAsync(admin, [], [safe.Id], Ct);

        Assert.Equal(400, refused!.Status);
        Assert.Equal("governance_not_allowed_as_default", refused.Code);
        Assert.Null(allowed);
    }

    [Fact]
    public async Task EditingARegistrationDefaultToAddAGovernancePermissionIsRefused()
    {
        var settings = new InMemorySystemSettingsStore();
        var (service, _) = Create(settings: settings);
        var admin = AdministratorCaller();
        var profile = (await service.CreateAsync(admin, new AccessProfileInput("Starter", "", [LariPermissions.RunsExecute]), Ct)).Value!;
        await settings.UpsertAsync(
            LariSystemSettings.CreateDefault(Tenant) with { DefaultProfileIds = [profile.Id] },
            Ct);

        var result = await service.UpdateAsync(
            admin,
            profile.Id,
            new AccessProfileInput(profile.Name, profile.Description, [LariPermissions.RunsExecute, LariPermissions.AuditRead], profile.Version),
            Ct);

        Assert.Equal(400, result.Failure!.Status);
        Assert.Equal("governance_not_allowed_as_default", result.Failure.Code);
    }

    [Fact]
    public void EveryPermissionThatReadsOrChangesOthersOrTheTenantIsFlaggedAsGovernance()
    {
        string[] mustBe =
        [
            LariPermissions.ProfilesManage, LariPermissions.SecretsManage, LariPermissions.SystemConfigure, LariPermissions.AuditRead,
            LariPermissions.AgentsManage, LariPermissions.IntegrationsManage, LariPermissions.ToolsPrivileged, LariPermissions.RunsManageAll
        ];
        foreach (var permission in mustBe)
        {
            Assert.True(LariPermissionCatalog.IsGovernance(permission), permission);
        }

        Assert.False(LariPermissionCatalog.IsGovernance(LariPermissions.RunsExecute));
        Assert.False(LariPermissionCatalog.IsGovernance(LariPermissions.StatusView));
    }

    // ---- L2: the audit trail of a committed change ----

    [Fact]
    public async Task AFailingAuditIsRetriedAndTheCommittedChangeStaysASuccess()
    {
        var audit = new FlakyAuditStore(failuresBeforeSuccess: 2);
        var (service, db) = Create(audit: audit);
        var target = await db.SeedAsync(Tenant, "target", ["viewer"], cancellationToken: Ct);

        var result = await service.ApplyUserAccessChangeAsync(new UserAccessChange(AdministratorCaller(), Tenant, target, IsActive: false, ["viewer"]), Ct);

        Assert.True(result.Succeeded, result.Failure?.Message);
        Assert.Equal(3, audit.Attempts);
        Assert.Single(audit.Entries);
    }

    [Fact]
    public async Task AnAuditThatNeverSucceedsDoesNotFailARequestWhoseChangeCommitted()
    {
        var audit = new FlakyAuditStore(failuresBeforeSuccess: int.MaxValue);
        var (service, db) = Create(audit: audit);
        var target = await db.SeedAsync(Tenant, "target", ["viewer"], cancellationToken: Ct);

        var result = await service.ApplyUserAccessChangeAsync(new UserAccessChange(AdministratorCaller(), Tenant, target, IsActive: false, ["viewer"]), Ct);

        Assert.True(result.Succeeded, result.Failure?.Message);
        Assert.False((await db.Memberships.GetAsync("target", Tenant, Ct))!.IsActive);
        Assert.Equal(3, audit.Attempts);
    }

    // ---- L3: the invalidation after a write does not use the request token ----

    [Fact]
    public async Task TheInvalidationAfterAWriteIgnoresTheRequestToken()
    {
        var invalidator = new TokenCapturingInvalidator();
        var (service, db) = Create(invalidator: invalidator);
        var target = await db.SeedAsync(Tenant, "target", ["viewer"], cancellationToken: Ct);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var result = await service.ApplyUserAccessChangeAsync(new UserAccessChange(AdministratorCaller(), Tenant, target, IsActive: false, ["viewer"]), source.Token);

        Assert.True(result.Succeeded, result.Failure?.Message);
        Assert.NotEmpty(invalidator.AfterWriteTokens);
        Assert.All(invalidator.AfterWriteTokens, token => Assert.False(token.CanBeCanceled));
    }

    private sealed class FlakyAuditStore(int failuresBeforeSuccess) : ISecurityAuditStore
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public List<SecurityAuditEntry> Entries { get; } = [];

        public ValueTask RecordAsync(SecurityAuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _attempts) <= failuresBeforeSuccess)
            {
                throw new InvalidOperationException("The audit store is down.");
            }

            lock (Entries)
            {
                Entries.Add(entry);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<SecurityAuditEntry>> ListAsync(string tenantId, string? userId, int limit, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<SecurityAuditEntry>>([.. Entries]);
    }

    private sealed class TokenCapturingInvalidator : IAccessInvalidator
    {
        public List<CancellationToken> AfterWriteTokens { get; } = [];

        public ValueTask InvalidateTenantAsync(string tenantId, string reason, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask InvalidateAfterWriteAsync(string tenantId, string reason, CancellationToken cancellationToken = default)
        {
            lock (AfterWriteTokens)
            {
                AfterWriteTokens.Add(cancellationToken);
            }

            return ValueTask.CompletedTask;
        }
    }
}
