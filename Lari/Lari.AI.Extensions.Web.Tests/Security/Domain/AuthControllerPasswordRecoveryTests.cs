using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Application;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security.Domain;

/// <summary>POST api/auth/password/forgot and /reset, and the administrator's reset token.</summary>
public sealed class AuthControllerPasswordRecoveryTests
{
    private const string Tenant = "default";
    private const string Password = "OldPass!12345";
    private const string NewPassword = "NewPass!67890";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Inbox : IPasswordResetNotifier
    {
        public TaskCompletionSource<PasswordResetNotification> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendAsync(PasswordResetNotification notification, CancellationToken cancellationToken = default)
        {
            Received.TrySetResult(notification);
            return Task.CompletedTask;
        }
    }

    private sealed record Setup(AuthController Controller, PasswordAuthenticationService Service, InMemoryUserAccessStore Users, string UserId);

    private static async Task<Setup> CreateAsync(IPasswordResetNotifier? notifier, bool selfRegistration = false)
    {
        var users = new InMemoryUserAccessStore();
        var tenants = new InMemoryTenantStore();
        await tenants.CreateAsync(new Tenant(Tenant, Tenant, TenantStatus.Active, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), Ct);
        var service = new PasswordAuthenticationService(users, new InMemoryAuthenticationSessionStore());
        var user = await service.RegisterAsync(new RegisterUserCommand(Tenant, "ana@example.com", "Ana", Password, UserName: "ana"), Ct);
        var settings = new InMemorySystemSettingsStore();
        if (selfRegistration)
        {
            await settings.UpsertAsync(LariSystemSettings.CreateDefault(Tenant) with { SelfRegistrationEnabled = true }, Ct);
        }

        var controller = new AuthController(
            service, users, settings, new ConfigurationBuilder().Build(), tenants,
            passwordResetNotifier: notifier)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return new Setup(controller, service, users, user.UserId);
    }

    [Fact]
    public async Task Forgot_ThenReset_ChangesThePasswordOnceAndEndsTheSessions()
    {
        var inbox = new Inbox();
        var setup = await CreateAsync(inbox);
        var session = await setup.Service.IssueSessionAsync(Tenant, setup.UserId, Ct);

        Assert.IsType<AcceptedResult>(await setup.Controller.ForgotPassword(new ForgotPasswordRequest(Tenant, "Ana@Example.com"), Ct));
        var token = (await inbox.Received.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Token;

        // A password below the policy does not spend the token.
        Assert.IsType<BadRequestObjectResult>(await setup.Controller.ResetPassword(new ResetPasswordRequest(Tenant, token, "short"), Ct));
        Assert.IsType<NoContentResult>(await setup.Controller.ResetPassword(new ResetPasswordRequest(Tenant, token, NewPassword), Ct));
        Assert.IsType<BadRequestObjectResult>(await setup.Controller.ResetPassword(new ResetPasswordRequest(Tenant, token, "Other!123456"), Ct));

        Assert.Null(await setup.Service.GetAccessProfileAsync(session!.AccessToken, Ct));
        Assert.NotNull(await setup.Service.AuthenticateAsync(Tenant, "ana", NewPassword, Ct));
        Assert.Null(await setup.Service.AuthenticateAsync(Tenant, "ana", Password, Ct));
    }

    [Fact]
    public async Task AToken_DiesWhenThePasswordIsChangedByAnotherWay()
    {
        var setup = await CreateAsync(notifier: null);
        var ticket = await setup.Service.CreatePasswordResetAsync(Tenant, setup.UserId, "admin", TimeSpan.FromHours(1), Ct);
        await setup.Service.ChangePasswordAsync(Tenant, setup.UserId, Password, NewPassword, Ct);

        Assert.IsType<BadRequestObjectResult>(
            await setup.Controller.ResetPassword(new ResetPasswordRequest(Tenant, ticket!.Token, "Other!123456"), Ct));
    }

    [Fact]
    public async Task ANewerToken_RevokesTheOneIssuedBefore()
    {
        var setup = await CreateAsync(notifier: null);
        var first = await setup.Service.CreatePasswordResetAsync(Tenant, setup.UserId, "admin", TimeSpan.FromHours(1), Ct);
        var second = await setup.Service.CreatePasswordResetAsync(Tenant, setup.UserId, "admin", TimeSpan.FromHours(1), Ct);

        Assert.IsType<BadRequestObjectResult>(
            await setup.Controller.ResetPassword(new ResetPasswordRequest(Tenant, first!.Token, NewPassword), Ct));
        Assert.IsType<NoContentResult>(
            await setup.Controller.ResetPassword(new ResetPasswordRequest(Tenant, second!.Token, NewPassword), Ct));
        Assert.IsType<BadRequestObjectResult>(
            await setup.Controller.ResetPassword(new ResetPasswordRequest(Tenant, second.Token, "Other!123456"), Ct));
    }

    [Fact]
    public async Task Forgot_ForAnUnknownAccount_AnswersTheSame()
    {
        var setup = await CreateAsync(new Inbox());

        Assert.IsType<AcceptedResult>(await setup.Controller.ForgotPassword(new ForgotPasswordRequest(Tenant, "nobody@example.com"), Ct));
    }

    [Fact]
    public async Task Register_WithANotifier_AnswersATakenEmailLikeANewOne()
    {
        var setup = await CreateAsync(new Inbox(), selfRegistration: true);

        var taken = Assert.IsType<AcceptedResult>(await setup.Controller.RegisterSelf(
            new SelfRegistrationRequest(Tenant, "fresh-name", "ana@example.com", "Ana", NewPassword), Ct));
        var fresh = Assert.IsType<AcceptedResult>(await setup.Controller.RegisterSelf(
            new SelfRegistrationRequest(Tenant, "other-name", "bia@example.com", "Bia", NewPassword), Ct));
        var takenName = await setup.Controller.RegisterSelf(
            new SelfRegistrationRequest(Tenant, "ana", "ana@example.com", "Ana", NewPassword), Ct);

        Assert.Equal(taken.Value!.ToString(), fresh.Value!.ToString());
        Assert.IsType<BadRequestObjectResult>(takenName);
        Assert.NotNull(await setup.Users.GetByEmailAsync(Tenant, "bia@example.com", Ct));
    }

    [Fact]
    public async Task Forgot_WithoutANotifier_IsNotFound()
    {
        var setup = await CreateAsync(notifier: null);

        Assert.IsType<NotFoundObjectResult>(await setup.Controller.ForgotPassword(new ForgotPasswordRequest(Tenant, "ana"), Ct));
    }

    [Fact]
    public async Task AnAdministratorReset_IsRefusedForAUserWithMoreAccessThanTheCaller()
    {
        var users = new InMemoryUserAccessStore();
        var memberships = new InMemoryTenantMembershipStore();
        var service = new PasswordAuthenticationService(users, new InMemoryAuthenticationSessionStore(), memberships: memberships);
        var admin = await service.RegisterAsync(
            new RegisterUserCommand(Tenant, "root@example.com", "Root", Password, [BuiltInAccessProfiles.AdministratorId]), Ct);
        var access = new AccessProfileService(
            memberships: memberships, users: users, settings: new InMemorySystemSettingsStore(), audit: new InMemorySecurityAuditStore());
        var account = (await users.GetByIdAsync(Tenant, admin.UserId, Ct))!;
        var weaker = new AccessCaller("someone-else", Tenant, new HashSet<string>(StringComparer.OrdinalIgnoreCase), false);

        var refused = await access.ValidatePasswordResetAsync(weaker, Tenant, account, Ct);

        Assert.Equal("profile_more_powerful", refused?.Code);
    }
}
