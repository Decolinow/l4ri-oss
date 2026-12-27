using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiMfaJourneyTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task MfaHttpEnrollmentChallengeRecoveryAndDisableHonorSessionAndOneTimeRules()
    {
        // The whole journey signs in far more often in a minute than one person at one address does, so the per-address limit
        // (covered by its own tests) is raised here; the lockout of wrong codes stays as configured by default.
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?> { ["Lari:RateLimiting:Auth:PermitPerMinute"] = "100" }
        };
        using var anonymousClient = factory.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var anonymousBegin = await anonymousClient.PostAsync(
            "/api/auth/mfa/enroll",
            content: null,
            cancellationToken);
        using var anonymousConfirm = await anonymousClient.PostAsJsonAsync(
            "/api/auth/mfa/enroll/confirm",
            new { code = "000000" },
            cancellationToken);
        using var anonymousDisable = await anonymousClient.PostAsJsonAsync(
            "/api/auth/mfa/disable",
            new { code = "000000" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousBegin.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousConfirm.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousDisable.StatusCode);

        await using var administrator = await CoreApiTestTenant.CreateAsync(factory);

        using var beginEnrollment = await administrator.Client.PostAsync(
            "/api/auth/mfa/enroll",
            content: null,
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, beginEnrollment.StatusCode);
        var enrollment = await beginEnrollment.Content.ReadFromJsonAsync<MfaEnrollmentResult>(
            JsonOptions,
            cancellationToken);
        Assert.NotNull(enrollment);
        Assert.False(string.IsNullOrWhiteSpace(enrollment.Secret));
        Assert.Contains("secret=", enrollment.OtpAuthUri, StringComparison.Ordinal);

        var invalidCode = FindInvalidCode(enrollment.Secret);
        using var invalidConfirmation = await administrator.Client.PostAsJsonAsync(
            "/api/auth/mfa/enroll/confirm",
            new { code = invalidCode },
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalidConfirmation.StatusCode);

        using var confirmationResponse = await administrator.Client.PostAsJsonAsync(
            "/api/auth/mfa/enroll/confirm",
            new { code = Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)) },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, confirmationResponse.StatusCode);
        var confirmation = await confirmationResponse.Content.ReadFromJsonAsync<MfaEnrollmentConfirmation>(
            JsonOptions,
            cancellationToken);
        Assert.NotNull(confirmation);
        Assert.Equal(8, confirmation.RecoveryCodes.Count);
        Assert.Equal(8, confirmation.RecoveryCodes.Distinct(StringComparer.Ordinal).Count());

        var users = factory.Services.GetRequiredService<IUserAccessStore>();
        var account = await users.GetByUserNameAsync(
            administrator.TenantId,
            administrator.UserName,
            cancellationToken);
        Assert.NotNull(account);
        Assert.True(account.MfaEnabled);
        Assert.NotNull(account.MfaSecret);
        Assert.NotEqual(enrollment.Secret, account.MfaSecret.CipherText);
        Assert.NotEqual(enrollment.Secret, account.MfaSecret.Iv);
        Assert.Equal(8, account.MfaRecoveryCodeHashes.Count);
        Assert.Contains(
            PasswordAuthenticationService.HashToken(confirmation.RecoveryCodes[0]),
            account.MfaRecoveryCodeHashes);
        Assert.All(confirmation.RecoveryCodes, code =>
            Assert.DoesNotContain(code, account.MfaRecoveryCodeHashes));

        var firstChallenge = await StartMfaChallengeAsync(administrator);
        using var invalidVerification = await VerifyMfaAsync(
            administrator.Client,
            firstChallenge,
            invalidCode);
        Assert.Equal(HttpStatusCode.Unauthorized, invalidVerification.StatusCode);

        using var validTotpVerification = await VerifyMfaAsync(
            administrator.Client,
            firstChallenge,
            Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.OK, validTotpVerification.StatusCode);
        var totpSession = await ReadAuthenticationResponseAsync(validTotpVerification, cancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(totpSession?.AccessToken));

        var recoveryChallenge = await StartMfaChallengeAsync(administrator);
        using var recoveryVerification = await VerifyMfaAsync(
            administrator.Client,
            recoveryChallenge,
            confirmation.RecoveryCodes[0]);
        Assert.Equal(HttpStatusCode.OK, recoveryVerification.StatusCode);
        var recoverySession = await ReadAuthenticationResponseAsync(recoveryVerification, cancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(recoverySession?.AccessToken));

        var accountAfterRecovery = await users.GetByUserNameAsync(
            administrator.TenantId,
            administrator.UserName,
            cancellationToken);
        Assert.NotNull(accountAfterRecovery);
        Assert.Equal(7, accountAfterRecovery.MfaRecoveryCodeHashes.Count);
        Assert.DoesNotContain(
            PasswordAuthenticationService.HashToken(confirmation.RecoveryCodes[0]),
            accountAfterRecovery.MfaRecoveryCodeHashes);

        var reuseChallenge = await StartMfaChallengeAsync(administrator);
        using var reusedRecoveryVerification = await VerifyMfaAsync(
            administrator.Client,
            reuseChallenge,
            confirmation.RecoveryCodes[0]);
        Assert.Equal(HttpStatusCode.Unauthorized, reusedRecoveryVerification.StatusCode);

        using var validTotpForDisableSession = await VerifyMfaAsync(
            administrator.Client,
            reuseChallenge,
            Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow.AddSeconds(30)));
        Assert.Equal(HttpStatusCode.OK, validTotpForDisableSession.StatusCode);
        var disableSession = await ReadAuthenticationResponseAsync(validTotpForDisableSession, cancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(disableSession?.AccessToken));
        administrator.Client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", disableSession.AccessToken);

        using var invalidDisable = await administrator.Client.PostAsJsonAsync(
            "/api/auth/mfa/disable",
            new { code = invalidCode },
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalidDisable.StatusCode);

        using var disable = await administrator.Client.PostAsJsonAsync(
            "/api/auth/mfa/disable",
            // Every code works once and the three open steps are used, so a recovery code turns it off.
            new { code = confirmation.RecoveryCodes[1] },
            cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, disable.StatusCode);

        var accountAfterDisable = await users.GetByUserNameAsync(
            administrator.TenantId,
            administrator.UserName,
            cancellationToken);
        Assert.NotNull(accountAfterDisable);
        Assert.False(accountAfterDisable.MfaEnabled);
        Assert.Null(accountAfterDisable.MfaSecret);
        Assert.Empty(accountAfterDisable.MfaRecoveryCodeHashes);

        using var loginAfterDisable = await administrator.Client.PostAsJsonAsync(
            "/api/auth/login",
            new
            {
                tenantId = administrator.TenantId,
                identifier = administrator.UserName,
                password = "Valid-password-42!"
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, loginAfterDisable.StatusCode);
        var loginAfterDisablePayload = await ReadAuthenticationResponseAsync(
            loginAfterDisable,
            cancellationToken);
        Assert.NotEqual(true, loginAfterDisablePayload?.MfaRequired);
        Assert.False(string.IsNullOrWhiteSpace(loginAfterDisablePayload?.AccessToken));
    }

    [Fact]
    public async Task MfaChallengeCodeIsNotAcceptedByTheExternalExchange()
    {
        await using var factory = new CoreApiFactory();
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var administrator = await CoreApiTestTenant.CreateAsync(factory);

        using var begin = await administrator.Client.PostAsync("/api/auth/mfa/enroll", content: null, cancellationToken);
        var enrollment = await begin.Content.ReadFromJsonAsync<MfaEnrollmentResult>(JsonOptions, cancellationToken);
        Assert.NotNull(enrollment);
        using var confirm = await administrator.Client.PostAsJsonAsync(
            "/api/auth/mfa/enroll/confirm",
            new { code = Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)) },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);

        var challenge = await StartMfaChallengeAsync(administrator);
        using var bypass = await administrator.Client.PostAsJsonAsync(
            "/api/auth/external/exchange",
            new { code = challenge },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, bypass.StatusCode);
        Assert.DoesNotContain("accessToken", await bypass.Content.ReadAsStringAsync(cancellationToken), StringComparison.OrdinalIgnoreCase);

        // The refused exchange did not spend the challenge: the second factor still completes it.
        using var verify = await VerifyMfaAsync(
            administrator.Client,
            challenge,
            Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
    }

    private static async Task<string> StartMfaChallengeAsync(CoreApiTestTenant tenant)
    {
        using var login = await tenant.Client.PostAsJsonAsync(
            "/api/auth/login",
            new
            {
                tenantId = tenant.TenantId,
                identifier = tenant.UserName,
                password = "Valid-password-42!"
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var payload = await ReadAuthenticationResponseAsync(login, TestContext.Current.CancellationToken);
        Assert.True(payload?.MfaRequired);
        Assert.False(string.IsNullOrWhiteSpace(payload?.MfaChallengeCode));
        return payload!.MfaChallengeCode!;
    }

    private static Task<HttpResponseMessage> VerifyMfaAsync(
        HttpClient client,
        string challengeCode,
        string code)
        => client.PostAsJsonAsync(
            "/api/auth/mfa/verify",
            new { mfaChallengeCode = challengeCode, code },
            TestContext.Current.CancellationToken);

    private static Task<AuthenticationResponse?> ReadAuthenticationResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
        => response.Content.ReadFromJsonAsync<AuthenticationResponse>(JsonOptions, cancellationToken);

    private static string FindInvalidCode(string secret)
    {
        for (var candidate = 0; candidate < 1_000_000; candidate++)
        {
            var code = candidate.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            if (!Totp.ValidateCode(secret, code))
            {
                return code;
            }
        }

        throw new InvalidOperationException("Could not find an invalid TOTP code.");
    }

    private sealed record AuthenticationResponse(
        string? AccessToken,
        bool? MfaRequired,
        string? MfaChallengeCode);
}
