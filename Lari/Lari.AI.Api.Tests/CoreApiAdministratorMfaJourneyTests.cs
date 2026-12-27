using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Identity.Authentication;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>A host that requires a second factor of administrators holds them to the account routes until they enroll.</summary>
public sealed class CoreApiAdministratorMfaJourneyTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static CoreApiFactory Factory() => new()
    {
        Settings = new Dictionary<string, string?> { ["Lari:Authentication:RequireMfaForAdministrators"] = "true" }
    };

    [Fact]
    public async Task AnAdministratorEnrollsBeforeAnythingElseAndCannotTurnItOff()
    {
        await using var factory = Factory();
        var ct = TestContext.Current.CancellationToken;
        await using var administrator = await CoreApiTestTenant.CreateAsync(factory);

        using var held = await administrator.Client.GetAsync("/api/auth/profiles", ct);
        Assert.Equal(HttpStatusCode.Forbidden, held.StatusCode);
        Assert.Contains("mfa_enrollment_required", await held.Content.ReadAsStringAsync(ct));

        using var me = await administrator.Client.GetAsync("/api/auth/me", ct);
        Assert.Contains("\"mfaRequired\":true", await me.Content.ReadAsStringAsync(ct));

        using var begin = await administrator.Client.PostAsync("/api/auth/mfa/enroll", content: null, ct);
        var enrollment = await begin.Content.ReadFromJsonAsync<MfaEnrollmentResult>(JsonOptions, ct);
        using var confirm = await administrator.Client.PostAsJsonAsync(
            "/api/auth/mfa/enroll/confirm", new { code = Totp.ComputeCode(enrollment!.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)) }, ct);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);

        using var released = await administrator.Client.GetAsync("/api/auth/profiles", ct);
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);

        using var disable = await administrator.Client.PostAsJsonAsync(
            "/api/auth/mfa/disable", new { code = Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow) }, ct);
        Assert.Equal(HttpStatusCode.Conflict, disable.StatusCode);
        Assert.Contains("mfa_required_for_administrator", await disable.Content.ReadAsStringAsync(ct));

        // A new phone: the factor moves without ever being off.
        using var replace = await administrator.Client.PostAsJsonAsync(
            "/api/auth/mfa/replace", new { code = Totp.ComputeCode(enrollment.Secret, DateTimeOffset.UtcNow) }, ct);
        var next = await replace.Content.ReadFromJsonAsync<MfaEnrollmentResult>(JsonOptions, ct);
        Assert.NotEqual(enrollment.Secret, next!.Secret);
        using var during = await administrator.Client.GetAsync("/api/auth/profiles", ct);
        Assert.Equal(HttpStatusCode.OK, during.StatusCode);
        using var moved = await administrator.Client.PostAsJsonAsync(
            "/api/auth/mfa/enroll/confirm", new { code = Totp.ComputeCode(next.Secret, DateTimeOffset.UtcNow.AddSeconds(-30)) }, ct);
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
    }

    [Fact]
    public async Task ANewInstallationWithASetupCodeRefusesTheFirstAdministratorWithoutIt()
    {
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?> { ["Authentication:BootstrapToken"] = "TESTE-setup-code" }
        };
        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateClient();
        object Body(string? bootstrapCode) => new
        {
            tenantId = "default",
            userName = "root",
            email = "root@example.test",
            displayName = "Root",
            password = "Valid-password-42!",
            bootstrapCode
        };

        using var status = await client.GetAsync("/api/auth/status", ct);
        Assert.Contains("\"bootstrapCodeRequired\":true", await status.Content.ReadAsStringAsync(ct));
        using var missing = await client.PostAsJsonAsync("/api/auth/bootstrap", Body(null), ct);
        using var wrong = await client.PostAsJsonAsync("/api/auth/bootstrap", Body("guess"), ct);
        using var right = await client.PostAsJsonAsync("/api/auth/bootstrap", Body("TESTE-setup-code"), ct);
        using var again = await client.PostAsJsonAsync("/api/auth/bootstrap", Body("TESTE-setup-code"), ct);

        Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Created, right.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }
}
