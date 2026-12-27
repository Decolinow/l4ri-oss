using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>Every way a session ends leaves an audit entry, and none of them carries a token or a password.</summary>
public sealed class CoreApiSessionEndAuditJourneyTests
{
    private const string Password = "Valid-password-42!";
    private const string NewPassword = "Another-password-43!";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task SigningOutIsAudited()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var token = tenant.Client.DefaultRequestHeaders.Authorization!.Parameter!;

        using var response = await tenant.Client.PostAsync("/api/auth/logout", content: null, ct);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        await AssertAuditedAsync(factory, tenant, SecurityAuditAction.SignedOut, token);
    }

    [Fact]
    public async Task SigningOutEverywhereIsAudited()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var token = tenant.Client.DefaultRequestHeaders.Authorization!.Parameter!;

        using var response = await tenant.Client.PostAsync("/api/auth/logout-all", content: null, ct);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        await AssertAuditedAsync(factory, tenant, SecurityAuditAction.SignedOutEverywhere, token);
    }

    [Fact]
    public async Task TurningTheSecondFactorOnAuditsTheEndOfTheOtherSessions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var token = tenant.Client.DefaultRequestHeaders.Authorization!.Parameter!;

        var secret = await EnableMfaAsync(tenant);

        await AssertAuditedAsync(factory, tenant, SecurityAuditAction.OtherSessionsRevoked, token, secret);
    }

    [Fact]
    public async Task TurningTheSecondFactorOffAuditsTheEndOfTheOtherSessions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var token = tenant.Client.DefaultRequestHeaders.Authorization!.Parameter!;
        var secret = await EnableMfaAsync(tenant);

        using var disable = await tenant.Client.PostAsJsonAsync(
            "/api/auth/mfa/disable", new { code = Totp.ComputeCode(secret, DateTimeOffset.UtcNow) }, ct);
        Assert.Equal(HttpStatusCode.NoContent, disable.StatusCode);

        var entries = await AssertAuditedAsync(factory, tenant, SecurityAuditAction.OtherSessionsRevoked, token, secret);
        Assert.Equal(2, entries.Count(entry => entry.Action == SecurityAuditAction.OtherSessionsRevoked));
    }

    [Fact]
    public async Task ChangingThePasswordIsAudited()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var token = tenant.Client.DefaultRequestHeaders.Authorization!.Parameter!;

        using var response = await tenant.Client.PostAsJsonAsync(
            "/api/auth/me/password", new { currentPassword = Password, newPassword = NewPassword }, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await AssertAuditedAsync(factory, tenant, SecurityAuditAction.PasswordChanged, token, Password, NewPassword);
    }

    [Fact]
    public async Task ResettingThePasswordIsAudited()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var userId = await UserIdAsync(factory, tenant);
        var ticket = await factory.Services.GetRequiredService<ILariAuthenticationService>()
            .CreatePasswordResetAsync(tenant.TenantId, userId, userId, TimeSpan.FromMinutes(5), ct);

        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync(
            "/api/auth/password/reset", new { tenantId = tenant.TenantId, token = ticket!.Token, newPassword = NewPassword }, ct);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        await AssertAuditedAsync(factory, tenant, SecurityAuditAction.PasswordReset, ticket.Token, NewPassword);
    }

    private static async Task<string> EnableMfaAsync(CoreApiTestTenant tenant)
    {
        var ct = TestContext.Current.CancellationToken;
        using var begin = await tenant.Client.PostAsync("/api/auth/mfa/enroll", content: null, ct);
        var enrollment = await begin.Content.ReadFromJsonAsync<MfaEnrollmentResult>(JsonOptions, ct);
        using var confirm = await tenant.Client.PostAsJsonAsync(
            "/api/auth/mfa/enroll/confirm", new { code = Totp.ComputeCode(enrollment!.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)) }, ct);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        return enrollment.Secret;
    }

    private static async Task<string> UserIdAsync(CoreApiFactory factory, CoreApiTestTenant tenant)
    {
        var account = await factory.Services.GetRequiredService<IUserAccessStore>()
            .GetByUserNameAsync(tenant.TenantId, tenant.UserName, TestContext.Current.CancellationToken);
        return account!.Profile.UserId;
    }

    private static async Task<IReadOnlyList<SecurityAuditEntry>> AssertAuditedAsync(
        CoreApiFactory factory, CoreApiTestTenant tenant, SecurityAuditAction action, params string[] secrets)
    {
        var userId = await UserIdAsync(factory, tenant);
        var entries = (await factory.Services.GetRequiredService<ISecurityAuditStore>()
            .ListAsync(tenant.TenantId, userId, 50, TestContext.Current.CancellationToken)).ToList();
        Assert.Contains(entries, entry => entry.Action == action);
        Assert.All(entries, entry => Assert.All(secrets, secret => Assert.DoesNotContain(secret, $"{entry.Detail} {entry.Identifier}")));
        return entries;
    }
}
