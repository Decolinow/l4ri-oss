using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Security.Domain;

public sealed class AuthenticationTests
{
    private static AesEncryptionService CreateEncryption()
        => new(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LARI_ENCRYPTION_KEY"] = "test-only-encryption-key-not-for-production-use",
            })
            .Build());
    [Fact]
    public async Task RegisterAndAuthenticate_ReturnsProfileRolesAndRevocableSession()
    {
        var users = new InMemoryUserAccessStore();
        var sessions = new InMemoryAuthenticationSessionStore();
        var authentication = new PasswordAuthenticationService(users, sessions);

        var registered = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "Developer@Example.com",
                "Lari Developer",
                "StrongPass!123",
                [BuiltInAccessProfiles.DeveloperId]), cancellationToken: TestContext.Current.CancellationToken);

        var rejected = await authentication.AuthenticateAsync(
            "tenant-1",
            "developer@example.com",
            "wrong-password", cancellationToken: TestContext.Current.CancellationToken);
        var result = await authentication.AuthenticateAsync(
            "tenant-1",
            "developer@example.com",
            "StrongPass!123", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(rejected);
        Assert.NotNull(result);
        var session = result.Session;
        Assert.NotNull(session);
        Assert.Equal(registered.UserId, session.Profile.UserId);
        Assert.Contains(LariRoles.Developer, session.Profile.Roles);
        var reread = await authentication.GetAccessProfileAsync(session.AccessToken, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(reread);
        Assert.Equal(registered.UserId, reread.UserId);
        Assert.Equal(registered.ProfileIds, reread.ProfileIds);
        Assert.Equal(registered.Permissions, reread.Permissions);
        Assert.Contains(LariPermissions.ToolsFilesWrite, reread.Permissions);

        await authentication.SignOutAsync(session.AccessToken, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(await authentication.GetAccessProfileAsync(session.AccessToken, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task MembershipProfilesDecideTheSessionClaims()
    {
        var users = new InMemoryUserAccessStore();
        var memberships = new InMemoryTenantMembershipStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            memberships: memberships);
        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "member@example.com",
                "Member",
                "StrongPass!123",
                [BuiltInAccessProfiles.DeveloperId]),
            TestContext.Current.CancellationToken);

        var membership = await memberships.GetAsync(
            profile.UserId,
            profile.TenantId,
            TestContext.Current.CancellationToken);
        await memberships.UpsertAsync(
            membership! with
            {
                ProfileIds = [BuiltInAccessProfiles.ViewerId],
                UpdatedAt = DateTimeOffset.UtcNow
            },
            TestContext.Current.CancellationToken);

        var session = await authentication.IssueSessionAsync(
            profile.TenantId,
            profile.UserId,
            TestContext.Current.CancellationToken);

        Assert.NotNull(session);
        Assert.Equal([LariRoles.Viewer], session!.Profile.Roles);
        Assert.Equal([LariPermissions.RunsExecute], session.Profile.Permissions);
        Assert.Equal([BuiltInAccessProfiles.ViewerId], session.Profile.ProfileIds);
        Assert.Equal(
            [LariRoles.Viewer],
            await authentication.GetRolesAsync(
                profile.TenantId,
                profile.UserId,
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RevokeTenantSessions_RemovesAllSessionsForPreviousContextOnly()
    {
        var users = new InMemoryUserAccessStore();
        var sessions = new InMemoryAuthenticationSessionStore();
        var authentication = new PasswordAuthenticationService(users, sessions);
        var first = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "member@example.com",
                "Member",
                "StrongPass!123"),
            TestContext.Current.CancellationToken);
        var second = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-2",
                "member@example.com",
                "Member",
                "StrongPass!123"),
            TestContext.Current.CancellationToken);

        var firstSession = await authentication.IssueSessionAsync(
            "tenant-1",
            first.UserId,
            TestContext.Current.CancellationToken);
        var secondSession = await authentication.IssueSessionAsync(
            "tenant-2",
            second.UserId,
            TestContext.Current.CancellationToken);
        Assert.NotNull(firstSession);
        Assert.NotNull(secondSession);

        await authentication.RevokeTenantSessionsAsync(
            first.UserId,
            "tenant-1",
            TestContext.Current.CancellationToken);

        Assert.Null(await authentication.GetAccessProfileAsync(
            firstSession!.AccessToken,
            TestContext.Current.CancellationToken));
        Assert.NotNull(await authentication.GetAccessProfileAsync(
            secondSession!.AccessToken,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RegisterAndAuthenticate_AcceptsNormalizedUserName()
    {
        var users = new InMemoryUserAccessStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore());

        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "Tenant-1",
                "developer@example.com",
                "Lari Developer",
                "StrongPass!123",
                UserName: "Lari.Dev"), cancellationToken: TestContext.Current.CancellationToken);
        var result = await authentication.AuthenticateAsync(
            "tenant-1",
            "LARI.DEV",
            "StrongPass!123", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("lari.dev", profile.UserName);
        Assert.Contains("Password", profile.AuthenticationProviders);
        Assert.NotNull(result);
        Assert.NotNull(result.Session);
        Assert.Equal(profile.UserId, result.Session.Profile.UserId);
    }

    [Fact]
    public async Task InactiveMembership_BlocksLoginAndSessionIssuance()
    {
        var users = new InMemoryUserAccessStore();
        var memberships = new InMemoryTenantMembershipStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            memberships: memberships);
        var cancellationToken = TestContext.Current.CancellationToken;
        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "member@example.com",
                "Tenant Member",
                "StrongPass!123"),
            cancellationToken);

        var membership = await memberships.GetAsync(profile.UserId, "tenant-1", cancellationToken);
        Assert.NotNull(membership);
        await memberships.UpsertAsync(
            membership! with
            {
                IsActive = false,
                UpdatedAt = DateTimeOffset.UtcNow
            },
            cancellationToken);

        Assert.Null(await authentication.AuthenticateAsync(
            "tenant-1",
            "member@example.com",
            "StrongPass!123",
            cancellationToken));
        Assert.Null(await authentication.IssueSessionAsync(
            "tenant-1",
            profile.UserId,
            cancellationToken));
    }

    [Fact]
    public async Task AuthenticateExternal_CreatesThenReusesLinkedAccount()
    {
        var users = new InMemoryUserAccessStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore());
        var command = new ExternalAuthenticationCommand(
            "tenant-1",
            "github",
            "github-subject-42",
            "social@example.com",
            "Social Developer",
            "social.dev",
            AllowRegistration: true,
            ProfileIds: [BuiltInAccessProfiles.ViewerId]);

        var created = await authentication.AuthenticateExternalAsync(command, cancellationToken: TestContext.Current.CancellationToken);
        var linked = await authentication.AuthenticateExternalAsync(
            command with { AllowRegistration = false }, cancellationToken: TestContext.Current.CancellationToken);
        var session = await authentication.IssueSessionAsync(
            created!.TenantId,
            created.UserId, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(linked);
        Assert.Equal(created.UserId, linked.UserId);
        Assert.Contains("GitHub", linked.AuthenticationProviders);
        Assert.NotNull(session);
        Assert.Equal(created.UserId, session.Profile.UserId);
        Assert.Single(await users.ListProfilesAsync("tenant-1", cancellationToken: TestContext.Current.CancellationToken));
    }

    private static PasswordAuthenticationService WithRules(Action<LariAuthenticationOptions> configure)
    {
        var options = new LariAuthenticationOptions();
        configure(options);
        return new PasswordAuthenticationService(
            new InMemoryUserAccessStore(),
            new InMemoryAuthenticationSessionStore(),
            new InMemoryLoginAttemptStore(),
            authenticationOptions: Microsoft.Extensions.Options.Options.Create(options));
    }

    [Fact]
    public async Task ASessionLastsAsLongAsTheConfiguredLifetimeAndTwelveHoursByDefault()
    {
        var shortLived = WithRules(options => options.SessionLifetimeMinutes = 30);
        var byDefault = WithRules(_ => { });
        foreach (var service in new[] { shortLived, byDefault })
        {
            await service.RegisterAsync(
                new RegisterUserCommand("tenant-1", "alice@example.com", "A", "StrongPass!123"),
                cancellationToken: TestContext.Current.CancellationToken);
        }

        var before = DateTimeOffset.UtcNow;
        var shortSession = (await shortLived.AuthenticateAsync("tenant-1", "alice@example.com", "StrongPass!123", cancellationToken: TestContext.Current.CancellationToken))!.Session!;
        var defaultSession = (await byDefault.AuthenticateAsync("tenant-1", "alice@example.com", "StrongPass!123", cancellationToken: TestContext.Current.CancellationToken))!.Session!;

        Assert.InRange(shortSession.ExpiresAt - before, TimeSpan.FromMinutes(29), TimeSpan.FromMinutes(31));
        Assert.InRange(defaultSession.ExpiresAt - before, TimeSpan.FromHours(11.9), TimeSpan.FromHours(12.1));
    }

    [Fact]
    public async Task AMinimumPasswordLengthAboveEightIsEnforcedWhenRegisteringAndChangingThePassword()
    {
        var service = WithRules(options => options.MinimumPasswordLength = 12);

        await Assert.ThrowsAsync<ArgumentException>(async () => await service.RegisterAsync(
            new RegisterUserCommand("tenant-1", "alice@example.com", "A", "Short!1234"),
            cancellationToken: TestContext.Current.CancellationToken));
        var profile = await service.RegisterAsync(
            new RegisterUserCommand("tenant-1", "alice@example.com", "A", "LongEnough!1234"),
            cancellationToken: TestContext.Current.CancellationToken);
        var change = await service.ChangePasswordAsync(
            "tenant-1", profile.UserId, "LongEnough!1234", "Short!1234", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(PasswordChangeFailure.PolicyViolation, change.Failure);
        Assert.Contains("at least 12 characters", change.Message);
    }

    [Fact]
    public async Task TheLockoutStartsAfterTheConfiguredNumberOfFailures()
    {
        var service = WithRules(options => options.MaxFailedSignIns = 2);
        await service.RegisterAsync(
            new RegisterUserCommand("tenant-1", "alice@example.com", "A", "StrongPass!123"),
            cancellationToken: TestContext.Current.CancellationToken);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.Null(await service.AuthenticateAsync("tenant-1", "alice@example.com", "wrong-password", cancellationToken: TestContext.Current.CancellationToken));
        }

        Assert.Null(await service.AuthenticateAsync("tenant-1", "alice@example.com", "StrongPass!123", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(nameof(LariAuthenticationOptions.SessionLifetimeMinutes), 0)]
    [InlineData(nameof(LariAuthenticationOptions.MinimumPasswordLength), 7)]
    [InlineData(nameof(LariAuthenticationOptions.MaxFailedSignIns), 0)]
    [InlineData(nameof(LariAuthenticationOptions.LockoutMinutes), 0)]
    public void AnOutOfRangeRuleIsRefusedAtStartAndNamesTheSetting(string setting, int value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => WithRules(options =>
            typeof(LariAuthenticationOptions).GetProperty(setting)!.SetValue(options, value)));

        Assert.Contains($"Lari:Authentication:{setting}", error.Message);
    }

    [Fact]
    public async Task AuthenticateAsync_LocksOutAfterTooManyFailedAttempts()
    {
        var users = new InMemoryUserAccessStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            new InMemoryLoginAttemptStore());
        await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "victim@example.com",
                "Victim",
                "CorrectPass!123"), cancellationToken: TestContext.Current.CancellationToken);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var failed = await authentication.AuthenticateAsync(
                "tenant-1",
                "victim@example.com",
                "wrong-password", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Null(failed);
        }

        // The account is now locked out: even the correct password must be
        // rejected until the lockout window elapses, otherwise the lockout
        // is purely cosmetic.
        var lockedOutEvenWithCorrectPassword = await authentication.AuthenticateAsync(
            "tenant-1",
            "victim@example.com",
            "CorrectPass!123", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(lockedOutEvenWithCorrectPassword);
    }

    [Fact]
    public async Task AuthenticateAsync_SuccessfulLoginResetsTheFailureCount()
    {
        var users = new InMemoryUserAccessStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            new InMemoryLoginAttemptStore());
        await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "user@example.com",
                "User",
                "CorrectPass!123"), cancellationToken: TestContext.Current.CancellationToken);

        await authentication.AuthenticateAsync("tenant-1", "user@example.com", "wrong-1", cancellationToken: TestContext.Current.CancellationToken);
        await authentication.AuthenticateAsync("tenant-1", "user@example.com", "wrong-2", cancellationToken: TestContext.Current.CancellationToken);
        var success = await authentication.AuthenticateAsync(
            "tenant-1",
            "user@example.com",
            "CorrectPass!123", cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(success);

        // Two more failures after a successful login: still well under the
        // 5-failure threshold, because the counter was reset on success.
        await authentication.AuthenticateAsync("tenant-1", "user@example.com", "wrong-3", cancellationToken: TestContext.Current.CancellationToken);
        await authentication.AuthenticateAsync("tenant-1", "user@example.com", "wrong-4", cancellationToken: TestContext.Current.CancellationToken);
        var stillNotLockedOut = await authentication.AuthenticateAsync(
            "tenant-1",
            "user@example.com",
            "CorrectPass!123", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(stillNotLockedOut);
    }

    [Fact]
    public async Task AuthenticateAsync_LockoutDoesNotAffectOtherTenantsOrIdentifiers()
    {
        var users = new InMemoryUserAccessStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            new InMemoryLoginAttemptStore());
        await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "target@example.com",
                "Target",
                "TargetPass!123"), cancellationToken: TestContext.Current.CancellationToken);
        await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "bystander@example.com",
                "Bystander",
                "BystanderPass!123"), cancellationToken: TestContext.Current.CancellationToken);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            await authentication.AuthenticateAsync(
                "tenant-1",
                "target@example.com",
                "wrong-password", cancellationToken: TestContext.Current.CancellationToken);
        }

        // A different identifier in the same tenant must be unaffected —
        // otherwise an attacker could lock out arbitrary users by name.
        var bystanderResult = await authentication.AuthenticateAsync(
            "tenant-1",
            "bystander@example.com",
            "BystanderPass!123", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(bystanderResult);
    }

    [Fact]
    public async Task HasRegisteredUsersAsync_IsScopedPerTenant()
    {
        var users = new InMemoryUserAccessStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore());

        Assert.False(await authentication.HasRegisteredUsersAsync("tenant-a", cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(await authentication.HasRegisteredUsersAsync("tenant-b", cancellationToken: TestContext.Current.CancellationToken));

        await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-a",
                "admin@example.com",
                "Tenant A Admin",
                "StrongPass!123",
                [LariRoles.Administrator]), cancellationToken: TestContext.Current.CancellationToken);

        // Bootstrapping tenant-a must not block tenant-b's own bootstrap:
        // the deployment-wide check this replaced would have returned true
        // for tenant-b here, permanently locking it out of
        // /api/auth/bootstrap.
        Assert.True(await authentication.HasRegisteredUsersAsync("tenant-a", cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(await authentication.HasRegisteredUsersAsync("tenant-b", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AuthenticateExternal_DoesNotLinkToAPreExistingPasswordAccount()
    {
        var users = new InMemoryUserAccessStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore());

        // An attacker (or anyone) registers the victim's email with a
        // password before the victim ever signs in with their real,
        // verified Google/GitHub identity.
        var squatted = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "victim@example.com",
                "Squatter",
                "AttackerPass!123"), cancellationToken: TestContext.Current.CancellationToken);

        var externalResult = await authentication.AuthenticateExternalAsync(
            new ExternalAuthenticationCommand(
                "tenant-1",
                "Google",
                "google-subject-victim",
                "victim@example.com",
                "Victim",
                "victim",
                AllowRegistration: true), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(externalResult);
        var account = await users.GetByIdAsync("tenant-1", squatted.UserId, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(account);
        Assert.Empty(account.ExternalLogins);
        Assert.Contains("Password", account.Profile.AuthenticationProviders);
        Assert.DoesNotContain("Google", account.Profile.AuthenticationProviders);
        Assert.Single(await users.ListProfilesAsync("tenant-1", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AuthenticateExternal_DoesNotCreateAccountWhenRegistrationIsDisabled()
    {
        var authentication = new PasswordAuthenticationService(
            new InMemoryUserAccessStore(),
            new InMemoryAuthenticationSessionStore());

        var profile = await authentication.AuthenticateExternalAsync(
            new ExternalAuthenticationCommand(
                "tenant-1",
                "Google",
                "google-subject-1",
                "blocked@example.com",
                "Blocked User",
                "blocked.user",
                AllowRegistration: false), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(profile);
    }

    [Fact]
    public async Task SettingsAndExternalCodeStores_PersistAndRedeemCodeOnlyOnce()
    {
        var settingsStore = new InMemorySystemSettingsStore();
        var codeStore = new InMemoryExternalSignInCodeStore();
        var settings = LariSystemSettings.CreateDefault("tenant-1") with
        {
            SelfRegistrationEnabled = false,
            GitHubAuthenticationEnabled = true,
            UpdatedBy = "admin-1"
        };
        var code = new ExternalSignInCode(
            "code-hash",
            "tenant-1",
            "user-1",
            DateTimeOffset.UtcNow.AddMinutes(1));

        await settingsStore.UpsertAsync(settings, cancellationToken: TestContext.Current.CancellationToken);
        await codeStore.SetAsync(code, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(settings, await settingsStore.GetAsync("tenant-1", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(code, await codeStore.RedeemAsync("code-hash", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Null(await codeStore.RedeemAsync("code-hash", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AuthorizeTool_RequiresMatchingRoleAndPermission()
    {
        var users = new InMemoryUserAccessStore();
        var memberships = new InMemoryTenantMembershipStore();
        var sessions = new InMemoryAuthenticationSessionStore();
        var authentication = new PasswordAuthenticationService(users, sessions, memberships: memberships);
        var developer = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "dev@example.com",
                "Developer",
                "StrongPass!123",
                [BuiltInAccessProfiles.DeveloperId]), cancellationToken: TestContext.Current.CancellationToken);
        var authorization = new DefaultAuthorizationService(new StoreEffectiveAccessResolver(users, memberships));
        var tool = new ToolDescriptor("write_file", "Writes a file", [])
        {
            RequiredRoles = [LariRoles.Developer],
            RequiredPermissions = [LariPermissions.ToolsExecute]
        };

        var allowed = await authorization.AuthorizeToolAsync(
            tool,
            CreateContext("tenant-1", developer.UserId), cancellationToken: TestContext.Current.CancellationToken);
        var denied = await authorization.AuthorizeToolAsync(
            tool,
            CreateContext("tenant-1", "missing-user"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(allowed.IsAllowed);
        Assert.False(denied.IsAllowed);
        Assert.NotNull(denied.Reason);
    }

    [Fact]
    public async Task AuthorizeTool_AdministratorBypassesSpecificToolRequirements()
    {
        var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
        var profile = await access.SeedAsync("tenant-1", "admin-1", profileIds: [BuiltInAccessProfiles.AdministratorId], cancellationToken: TestContext.Current.CancellationToken);
        var authorization = new DefaultAuthorizationService(access.Resolver);

        var decision = await authorization.AuthorizeToolAsync(
            new ToolDescriptor("delete_file", "Deletes a file", [])
            {
                RequiredRoles = [LariRoles.Operator],
                RequiredPermissions = [LariPermissions.ToolsPrivileged]
            },
            CreateContext("tenant-1", profile.Profile.UserId), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(decision.IsAllowed);
    }

    [Fact]
    public async Task Mfa_EnrollmentThenLogin_RequiresChallengeAndIssuesSessionOnValidCode()
    {
        var users = new InMemoryUserAccessStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            encryption: CreateEncryption());
        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "mfa-user@example.com",
                "MFA User",
                "StrongPass!123"), cancellationToken: TestContext.Current.CancellationToken);

        var enrollment = await authentication.BeginMfaEnrollmentAsync("tenant-1", profile.UserId, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEmpty(enrollment.Secret);
        Assert.StartsWith("otpauth://totp/", enrollment.OtpAuthUri);

        var confirmation = await authentication.ConfirmMfaEnrollmentAsync(
            "tenant-1",
            profile.UserId,
            Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)), cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(confirmation);
        Assert.Equal(8, confirmation.RecoveryCodes.Count);

        var loginOutcome = await authentication.AuthenticateAsync(
            "tenant-1",
            "mfa-user@example.com",
            "StrongPass!123", cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(loginOutcome);
        Assert.Null(loginOutcome.Session);
        Assert.NotNull(loginOutcome.MfaChallengeCode);

        var wrongCode = await authentication.VerifyMfaChallengeAsync(
            loginOutcome.MfaChallengeCode,
            "000000", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(wrongCode);

        // The wrong-code attempt above must not have consumed the
        // single-use challenge — otherwise a mistyped code would lock the
        // user out of an already-verified password login.
        var session = await authentication.VerifyMfaChallengeAsync(
            loginOutcome.MfaChallengeCode,
            Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow), cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(session);
        Assert.Equal(profile.UserId, session.Profile.UserId);
    }

    [Fact]
    public async Task Mfa_RepeatedWrongChallengeCode_LocksOutFurtherAttemptsAgainstThatChallenge()
    {
        var users = new InMemoryUserAccessStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            encryption: CreateEncryption());
        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "mfa-lockout@example.com",
                "MFA Lockout User",
                "StrongPass!123"), cancellationToken: TestContext.Current.CancellationToken);
        var enrollment = await authentication.BeginMfaEnrollmentAsync("tenant-1", profile.UserId, cancellationToken: TestContext.Current.CancellationToken);
        await authentication.ConfirmMfaEnrollmentAsync(
            "tenant-1", profile.UserId, Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)), cancellationToken: TestContext.Current.CancellationToken);

        var loginOutcome = await authentication.AuthenticateAsync(
            "tenant-1", "mfa-lockout@example.com", "StrongPass!123", cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(loginOutcome?.MfaChallengeCode);

        // 5 wrong guesses (MaxFailedMfaAttempts) against the same challenge trips the lockout.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var result = await authentication.VerifyMfaChallengeAsync(
                loginOutcome.MfaChallengeCode, "000000", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Null(result);
        }

        // The correct code no longer works once locked out, even though the challenge itself
        // has not expired and was never actually consumed by a wrong guess.
        var correctCode = Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow);
        var lockedOutResult = await authentication.VerifyMfaChallengeAsync(
            loginOutcome.MfaChallengeCode, correctCode, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(lockedOutResult);
    }

    // Many password steps and then all codes at once: each call must count before its code is checked.
    [Fact]
    public async Task Mfa_GuessesSentAtOnceOverManyChallenges_StayWithinTheAccountLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        var audit = new InMemorySecurityAuditStore();
        var authentication = new PasswordAuthenticationService(
            new InMemoryUserAccessStore(),
            new InMemoryAuthenticationSessionStore(),
            encryption: CreateEncryption(),
            auditStore: audit,
            loginAttempts: new SlowLoginAttemptStore());
        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand("tenant-1", "mfa-burst@example.com", "MFA Burst User", "StrongPass!123"), ct);
        var enrollment = await authentication.BeginMfaEnrollmentAsync("tenant-1", profile.UserId, ct);
        await authentication.ConfirmMfaEnrollmentAsync(
            "tenant-1", profile.UserId, Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)), ct);
        var challenges = new List<string>();
        for (var index = 0; index < 30; index++)
        {
            var login = await authentication.AuthenticateAsync("tenant-1", "mfa-burst@example.com", "StrongPass!123", ct);
            challenges.Add(login!.MfaChallengeCode!);
        }

        await Task.WhenAll(challenges.Select(challenge => authentication.VerifyMfaChallengeAsync(challenge, "not-a-code", ct).AsTask()));

        var checkedCodes = (await audit.ListAsync("tenant-1", null, 200, ct))
            .Count(entry => entry.Action is SecurityAuditAction.MfaChallengeFailed or SecurityAuditAction.AccountLockedOut);
        Assert.InRange(checkedCodes, 1, 10);
    }

    // Two replicas share the attempt store; the same code sent to both at once signs in only once.
    [Fact]
    public async Task Mfa_TheSameTotpCodeSignsInOnlyOnce_AcrossReplicas()
    {
        var ct = TestContext.Current.CancellationToken;
        var users = new InMemoryUserAccessStore();
        var sessions = new InMemoryAuthenticationSessionStore();
        var challenges = new InMemoryExternalSignInCodeStore();
        var attempts = new InMemoryLoginAttemptStore();
        var encryption = CreateEncryption();
        var memberships = new Lari.AI.Runtime.Identity.Infrastructure.InMemory.InMemoryTenantMembershipStore();
        PasswordAuthenticationService Replica() => new(
            users, sessions, loginAttempts: attempts, mfaChallenges: challenges, encryption: encryption, memberships: memberships);
        var first = Replica();
        var second = Replica();
        var profile = await first.RegisterAsync(
            new RegisterUserCommand("tenant-1", "replay-user@example.com", "Replay User", "StrongPass!123"), ct);
        var enrollment = await first.BeginMfaEnrollmentAsync("tenant-1", profile.UserId, ct);
        await first.ConfirmMfaEnrollmentAsync(
            "tenant-1", profile.UserId, Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)), ct);
        var one = await first.AuthenticateAsync("tenant-1", "replay-user@example.com", "StrongPass!123", cancellationToken: ct);
        var two = await second.AuthenticateAsync("tenant-1", "replay-user@example.com", "StrongPass!123", cancellationToken: ct);
        var code = Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow);

        var results = await Task.WhenAll(
            first.VerifyMfaChallengeAsync(one!.MfaChallengeCode!, code, ct).AsTask(),
            second.VerifyMfaChallengeAsync(two!.MfaChallengeCode!, code, ct).AsTask());

        Assert.Single(results, session => session is not null);
        Assert.False(await second.DisableMfaAsync("tenant-1", profile.UserId, code, ct));
    }

    private sealed class SlowLoginAttemptStore : ILoginAttemptStore
    {
        private readonly InMemoryLoginAttemptStore _inner = new();

        public async ValueTask<LoginAttemptState?> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            await Task.Delay(20, cancellationToken);
            return await _inner.GetAsync(key, cancellationToken);
        }

        public ValueTask SetAsync(string key, LoginAttemptState state, CancellationToken cancellationToken = default)
            => _inner.SetAsync(key, state, cancellationToken);

        public ValueTask ResetAsync(string key, CancellationToken cancellationToken = default)
            => _inner.ResetAsync(key, cancellationToken);
    }

    [Fact]
    public async Task Mfa_RecoveryCode_IsSingleUse()
    {
        var users = new InMemoryUserAccessStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            encryption: CreateEncryption());
        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "recovery-user@example.com",
                "Recovery User",
                "StrongPass!123"), cancellationToken: TestContext.Current.CancellationToken);
        var enrollment = await authentication.BeginMfaEnrollmentAsync("tenant-1", profile.UserId, cancellationToken: TestContext.Current.CancellationToken);
        var confirmation = await authentication.ConfirmMfaEnrollmentAsync(
            "tenant-1",
            profile.UserId,
            Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)), cancellationToken: TestContext.Current.CancellationToken);
        var recoveryCode = confirmation!.RecoveryCodes[0];

        var firstLogin = await authentication.AuthenticateAsync(
            "tenant-1", "recovery-user@example.com", "StrongPass!123", cancellationToken: TestContext.Current.CancellationToken);
        var firstSession = await authentication.VerifyMfaChallengeAsync(
            firstLogin!.MfaChallengeCode!, recoveryCode, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(firstSession);

        var secondLogin = await authentication.AuthenticateAsync(
            "tenant-1", "recovery-user@example.com", "StrongPass!123", cancellationToken: TestContext.Current.CancellationToken);
        var secondAttempt = await authentication.VerifyMfaChallengeAsync(
            secondLogin!.MfaChallengeCode!, recoveryCode, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(secondAttempt);
    }

    [Fact]
    public async Task Mfa_DisableRequiresValidCode_ThenLoginNoLongerChallenges()
    {
        var users = new InMemoryUserAccessStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            encryption: CreateEncryption());
        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "disable-user@example.com",
                "Disable User",
                "StrongPass!123"), cancellationToken: TestContext.Current.CancellationToken);
        var enrollment = await authentication.BeginMfaEnrollmentAsync("tenant-1", profile.UserId, cancellationToken: TestContext.Current.CancellationToken);
        await authentication.ConfirmMfaEnrollmentAsync(
            "tenant-1",
            profile.UserId,
            Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)), cancellationToken: TestContext.Current.CancellationToken);

        var rejectedDisable = await authentication.DisableMfaAsync(
            "tenant-1", profile.UserId, "000000", cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(rejectedDisable);

        var disabled = await authentication.DisableMfaAsync(
            "tenant-1",
            profile.UserId,
            Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(disabled);

        var loginOutcome = await authentication.AuthenticateAsync(
            "tenant-1", "disable-user@example.com", "StrongPass!123", cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(loginOutcome);
        Assert.NotNull(loginOutcome.Session);
        Assert.Null(loginOutcome.MfaChallengeCode);
    }

    [Fact]
    public async Task Mfa_DisableIsLockedAfterTooManyWrongCodes()
    {
        var ct = TestContext.Current.CancellationToken;
        var authentication = new PasswordAuthenticationService(
            new InMemoryUserAccessStore(),
            new InMemoryAuthenticationSessionStore(),
            encryption: CreateEncryption());
        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand("tenant-1", "brute-user@example.com", "Brute User", "StrongPass!123"), ct);
        var enrollment = await authentication.BeginMfaEnrollmentAsync("tenant-1", profile.UserId, ct);
        await authentication.ConfirmMfaEnrollmentAsync(
            "tenant-1", profile.UserId, Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)), ct);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.False(await authentication.DisableMfaAsync("tenant-1", profile.UserId, "not-a-code", ct));
        }

        Assert.False(await authentication.DisableMfaAsync(
            "tenant-1", profile.UserId, Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow), ct));
    }

    [Fact]
    public async Task Mfa_AnEnabledFactorCannotBeReplacedWithOnlyASession()
    {
        var ct = TestContext.Current.CancellationToken;
        var authentication = new PasswordAuthenticationService(
            new InMemoryUserAccessStore(),
            new InMemoryAuthenticationSessionStore(),
            encryption: CreateEncryption());
        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand("tenant-1", "replace-user@example.com", "Replace User", "StrongPass!123"), ct);
        var enrollment = await authentication.BeginMfaEnrollmentAsync("tenant-1", profile.UserId, ct);
        await authentication.ConfirmMfaEnrollmentAsync(
            "tenant-1", profile.UserId, Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)), ct);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await authentication.BeginMfaEnrollmentAsync("tenant-1", profile.UserId, ct));
    }

    [Fact]
    public async Task Mfa_GuessesAreCountedAcrossChallengesOfOneAccount()
    {
        var ct = TestContext.Current.CancellationToken;
        var authentication = new PasswordAuthenticationService(
            new InMemoryUserAccessStore(),
            new InMemoryAuthenticationSessionStore(),
            encryption: CreateEncryption());
        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand("tenant-1", "guess-user@example.com", "Guess User", "StrongPass!123"), ct);
        var enrollment = await authentication.BeginMfaEnrollmentAsync("tenant-1", profile.UserId, ct);
        await authentication.ConfirmMfaEnrollmentAsync(
            "tenant-1", profile.UserId, Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)), ct);

        // Two challenges of five wrong codes each: a new password step does not start the count again.
        for (var challenge = 0; challenge < 2; challenge++)
        {
            var login = await authentication.AuthenticateAsync("tenant-1", "guess-user@example.com", "StrongPass!123", cancellationToken: ct);
            for (var attempt = 0; attempt < 5; attempt++)
            {
                Assert.Null(await authentication.VerifyMfaChallengeAsync(login!.MfaChallengeCode!, "not-a-code", ct));
            }
        }

        var last = await authentication.AuthenticateAsync("tenant-1", "guess-user@example.com", "StrongPass!123", cancellationToken: ct);
        Assert.Null(await authentication.VerifyMfaChallengeAsync(
            last!.MfaChallengeCode!, Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow), ct));
    }

    [Fact]
    public async Task Mfa_LoginRecordsSecurityAuditTrail()
    {
        var users = new InMemoryUserAccessStore();
        var auditStore = new InMemorySecurityAuditStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            encryption: CreateEncryption(),
            auditStore: auditStore);
        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "tenant-1",
                "audit-user@example.com",
                "Audit User",
                "StrongPass!123"), cancellationToken: TestContext.Current.CancellationToken);

        await authentication.AuthenticateAsync(
            "tenant-1", "audit-user@example.com", "wrong-password", cancellationToken: TestContext.Current.CancellationToken);
        await authentication.AuthenticateAsync(
            "tenant-1", "audit-user@example.com", "StrongPass!123", cancellationToken: TestContext.Current.CancellationToken);

        var entries = await auditStore.ListAsync("tenant-1", profile.UserId, 50, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(entries, entry => entry.Action == SecurityAuditAction.LoginFailed);
        Assert.Contains(entries, entry => entry.Action == SecurityAuditAction.LoginSucceeded);
    }

    private static ToolInvocationContext CreateContext(string tenantId, string userId)
        => new("call-1", "tool", "{}", AgentRunId.Create(), tenantId)
        {
            UserId = userId
        };
}
