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

/// <summary>A change of the second factor ends every other session of the user and keeps the one that made it.</summary>
public sealed class CoreApiMfaSessionJourneyTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task EnablingAndDisablingTheSecondFactorEndTheOtherSessionsAndKeepTheCurrentOne()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new CoreApiFactory();
        await using var current = await CoreApiTestTenant.CreateAsync(factory);
        using var other = await SignInAsync(factory, current);

        using var begin = await current.Client.PostAsync("/api/auth/mfa/enroll", content: null, ct);
        var enrollment = await begin.Content.ReadFromJsonAsync<MfaEnrollmentResult>(JsonOptions, ct);
        using var confirm = await current.Client.PostAsJsonAsync(
            "/api/auth/mfa/enroll/confirm", new { code = Totp.ComputeCode(enrollment!.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)) }, ct);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);

        await AssertStatusAsync(other, HttpStatusCode.Unauthorized);
        await AssertStatusAsync(current.Client, HttpStatusCode.OK);

        // A session opened after the factor was turned on, to be ended when it is turned off.
        using var second = await SignInAsync(factory, current, enrollment.Secret);
        using var disable = await current.Client.PostAsJsonAsync(
            "/api/auth/mfa/disable", new { code = Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow.AddSeconds(30)) }, ct);
        Assert.Equal(HttpStatusCode.NoContent, disable.StatusCode);

        await AssertStatusAsync(second, HttpStatusCode.Unauthorized);
        await AssertStatusAsync(current.Client, HttpStatusCode.OK);

        var account = await factory.Services.GetRequiredService<IUserAccessStore>()
            .GetByUserNameAsync(current.TenantId, current.UserName, ct);
        var entries = await factory.Services.GetRequiredService<ISecurityAuditStore>()
            .ListAsync(current.TenantId, account!.Profile.UserId, 50, ct);
        Assert.Contains(entries, entry => entry.Action == SecurityAuditAction.MfaEnabled);
        Assert.Contains(entries, entry => entry.Action == SecurityAuditAction.MfaDisabled);
    }

    private static async Task AssertStatusAsync(HttpClient client, HttpStatusCode expected)
    {
        using var response = await client.GetAsync("/api/auth/me", TestContext.Current.CancellationToken);
        Assert.Equal(expected, response.StatusCode);
    }

    // A new client with its own session; the secret answers the second step when the factor is on.
    private static async Task<HttpClient> SignInAsync(CoreApiFactory factory, CoreApiTestTenant tenant, string? secret = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { tenantId = tenant.TenantId, identifier = tenant.UserName, password = "Valid-password-42!" },
            ct);
        login.EnsureSuccessStatusCode();
        var payload = await login.Content.ReadFromJsonAsync<SignIn>(JsonOptions, ct);
        if (secret is not null)
        {
            using var verify = await client.PostAsJsonAsync(
                "/api/auth/mfa/verify",
                new { mfaChallengeCode = payload!.MfaChallengeCode, code = Totp.ComputeCode(secret, DateTimeOffset.UtcNow) },
                ct);
            verify.EnsureSuccessStatusCode();
            payload = await verify.Content.ReadFromJsonAsync<SignIn>(JsonOptions, ct);
        }

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payload!.AccessToken);
        await AssertStatusAsync(client, HttpStatusCode.OK);
        return client;
    }

    private sealed record SignIn(string? AccessToken, string? MfaChallengeCode);
}
