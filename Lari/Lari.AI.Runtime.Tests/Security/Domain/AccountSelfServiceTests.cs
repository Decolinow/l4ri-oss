using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Security.Domain;

/// <summary>Display name and password changes made by the signed-in user.</summary>
public sealed class AccountSelfServiceTests
{
    private const string Tenant = "tenant-1";
    private const string OldPassword = "OldPass!12345";
    private const string NewPassword = "NewPass!67890";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Fixture(
        PasswordAuthenticationService Service,
        InMemorySecurityAuditStore Audit,
        UserAccessProfile User,
        AuthenticationResult FirstSession);

    private static async Task<Fixture> CreateAsync()
    {
        var audit = new InMemorySecurityAuditStore();
        var service = new PasswordAuthenticationService(
            new InMemoryUserAccessStore(),
            new InMemoryAuthenticationSessionStore(),
            auditStore: audit);
        var user = await service.RegisterAsync(
            new RegisterUserCommand(Tenant, "ana@example.com", "Ana", OldPassword),
            cancellationToken: Ct);
        var login = await service.AuthenticateAsync(Tenant, "ana@example.com", OldPassword, cancellationToken: Ct);
        return new Fixture(service, audit, user, login!.Session!);
    }

    [Fact]
    public async Task UpdateDisplayName_TrimsStoresAndAudits()
    {
        var f = await CreateAsync();

        var updated = await f.Service.UpdateDisplayNameAsync(Tenant, f.User.UserId, "  Ana Souza  ", Ct);

        Assert.Equal("Ana Souza", updated!.DisplayName);
        var profile = await f.Service.GetAccessProfileAsync(f.FirstSession.AccessToken, Ct);
        Assert.Equal("Ana Souza", profile!.DisplayName);
        var entries = await f.Audit.ListAsync(Tenant, f.User.UserId, 50, Ct);
        Assert.Contains(entries, entry => entry.Action == SecurityAuditAction.ProfileUpdated);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\u0007name")]
    public async Task UpdateDisplayName_InvalidName_Throws(string name)
    {
        var f = await CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await f.Service.UpdateDisplayNameAsync(Tenant, f.User.UserId, name, Ct));
    }

    [Fact]
    public async Task UpdateDisplayName_TooLong_Throws()
    {
        var f = await CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await f.Service.UpdateDisplayNameAsync(Tenant, f.User.UserId, new string('a', 81), Ct));
    }

    [Fact]
    public async Task UpdateDisplayName_UnknownUser_ReturnsNull()
    {
        var f = await CreateAsync();

        Assert.Null(await f.Service.UpdateDisplayNameAsync(Tenant, "nobody", "Name", Ct));
    }

    [Fact]
    public async Task ChangePassword_Success_RevokesOldSessionsIssuesANewOneAndAuditsWithoutSecrets()
    {
        var f = await CreateAsync();
        var otherBrowser = await f.Service.AuthenticateAsync(Tenant, "ana@example.com", OldPassword, cancellationToken: Ct);

        var result = await f.Service.ChangePasswordAsync(Tenant, f.User.UserId, OldPassword, NewPassword, Ct);

        Assert.NotNull(result.Session);
        Assert.Null(result.Failure);
        Assert.Null(await f.Service.GetAccessProfileAsync(f.FirstSession.AccessToken, Ct));
        Assert.Null(await f.Service.GetAccessProfileAsync(otherBrowser!.Session!.AccessToken, Ct));
        Assert.NotNull(await f.Service.GetAccessProfileAsync(result.Session!.AccessToken, Ct));

        Assert.Null(await f.Service.AuthenticateAsync(Tenant, "ana@example.com", OldPassword, cancellationToken: Ct));
        Assert.NotNull(await f.Service.AuthenticateAsync(Tenant, "ana@example.com", NewPassword, cancellationToken: Ct));

        var entries = await f.Audit.ListAsync(Tenant, f.User.UserId, 50, Ct);
        Assert.Contains(entries, entry => entry.Action == SecurityAuditAction.PasswordChanged);
        Assert.DoesNotContain(entries, entry =>
            entry.Detail.Contains(OldPassword, StringComparison.Ordinal)
            || entry.Detail.Contains(NewPassword, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChangePassword_WrongCurrentPassword_FailsAndKeepsTheSessions()
    {
        var f = await CreateAsync();

        var result = await f.Service.ChangePasswordAsync(Tenant, f.User.UserId, "not-the-password", NewPassword, Ct);

        Assert.Null(result.Session);
        Assert.Equal(PasswordChangeFailure.InvalidCurrentPassword, result.Failure);
        Assert.NotNull(await f.Service.GetAccessProfileAsync(f.FirstSession.AccessToken, Ct));
        Assert.NotNull(await f.Service.AuthenticateAsync(Tenant, "ana@example.com", OldPassword, cancellationToken: Ct));
        var entries = await f.Audit.ListAsync(Tenant, f.User.UserId, 50, Ct);
        Assert.Contains(entries, entry => entry.Action == SecurityAuditAction.PasswordChangeFailed);
    }

    [Fact]
    public async Task ChangePassword_RepeatedWrongGuesses_LockTheChangeEvenForTheRightPassword()
    {
        var f = await CreateAsync();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            await f.Service.ChangePasswordAsync(Tenant, f.User.UserId, "wrong-" + attempt, NewPassword, Ct);
        }

        var result = await f.Service.ChangePasswordAsync(Tenant, f.User.UserId, OldPassword, NewPassword, Ct);

        Assert.Null(result.Session);
        Assert.Equal(PasswordChangeFailure.InvalidCurrentPassword, result.Failure);
        Assert.Contains("Too many", result.Message);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("")]
    public async Task ChangePassword_NewPasswordBelowPolicy_IsRejected(string newPassword)
    {
        var f = await CreateAsync();

        var result = await f.Service.ChangePasswordAsync(Tenant, f.User.UserId, OldPassword, newPassword, Ct);

        Assert.Equal(PasswordChangeFailure.PolicyViolation, result.Failure);
        Assert.NotNull(await f.Service.GetAccessProfileAsync(f.FirstSession.AccessToken, Ct));
    }

    [Fact]
    public async Task ChangePassword_SameAsCurrent_IsRejected()
    {
        var f = await CreateAsync();

        var result = await f.Service.ChangePasswordAsync(Tenant, f.User.UserId, OldPassword, OldPassword, Ct);

        Assert.Equal(PasswordChangeFailure.PolicyViolation, result.Failure);
        // A policy refusal is audited like the other refusals of a password change (and carries no secret).
        var entries = await f.Audit.ListAsync(Tenant, f.User.UserId, 50, Ct);
        Assert.Contains(entries, entry => entry.Action == SecurityAuditAction.PasswordChangeFailed);
        Assert.DoesNotContain(entries, entry => (entry.Detail ?? string.Empty).Contains(OldPassword, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChangePassword_AccountWithoutLocalPassword_IsRefused()
    {
        var users = new InMemoryUserAccessStore();
        var service = new PasswordAuthenticationService(users, new InMemoryAuthenticationSessionStore());
        var external = await service.AuthenticateExternalAsync(
            new ExternalAuthenticationCommand(Tenant, "GitHub", "subject-1", "ext@example.com", "Ext", null, true),
            Ct);

        var result = await service.ChangePasswordAsync(Tenant, external!.UserId, "anything", NewPassword, Ct);

        Assert.Equal(PasswordChangeFailure.NoLocalPassword, result.Failure);
    }
}
