using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The System status and Storage and health endpoints against the real host composition: the bootstrap administrator reads the host
/// section (it holds <c>lari.platform.view</c>), a tenant administrator without that permission does not, no endpoint or support report
/// carries a configured secret, and the install-wide figures never reach a caller without the permission.
/// </summary>
public sealed class CoreApiSystemStatusJourneyTests
{
    private const string Password = "Valid-password-42!";
    private const string EncryptionKey = "test-key-with-more-than-thirty-two-characters";
    private const string ProviderKey = "sk-or-journey-secret-key-0123456789";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", EncryptionKey);
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-system-status-tests"));
            builder.UseSetting("Frontend:BaseUrl", string.Empty);
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            // A configured provider key: the status counts the provider as configured and must never print the key.
            builder.UseSetting("OPENROUTER_API_KEY", ProviderKey);
        }
    }

    private static void AssertNoSecret(string text, string endpoint)
    {
        Assert.DoesNotContain(Password, text, StringComparison.Ordinal);
        Assert.DoesNotContain(EncryptionKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain(ProviderKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-or-", text, StringComparison.Ordinal);
        Assert.False(text.Contains("password=", StringComparison.OrdinalIgnoreCase), $"{endpoint} carries a password");
        Assert.False(text.Contains("Bearer ", StringComparison.OrdinalIgnoreCase), $"{endpoint} carries a bearer token");
    }

    [Fact]
    public async Task TheBootstrapAdministrator_ReadsStatusStorageAndTheSupportReport_WithoutAnySecret()
    {
        await using var factory = new Factory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);

        using var status = await admin.Client.GetAsync("/api/admin/system/status", Ct);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        var statusText = await status.Content.ReadAsStringAsync(Ct);
        using var statusDocument = JsonDocument.Parse(statusText);
        var root = statusDocument.RootElement;
        // The first administrator holds the platform permission, so the install-wide section is there.
        Assert.Equal(JsonValueKind.Object, root.GetProperty("host").ValueKind);
        Assert.Equal(JsonValueKind.Array, root.GetProperty("host").GetProperty("health").GetProperty("items").ValueKind);
        Assert.Equal(JsonValueKind.Array, root.GetProperty("attention").ValueKind);

        using var storage = await admin.Client.GetAsync("/api/admin/system/storage", Ct);
        Assert.Equal(HttpStatusCode.OK, storage.StatusCode);
        var storageText = await storage.Content.ReadAsStringAsync(Ct);
        using var storageDocument = JsonDocument.Parse(storageText);
        Assert.False(storageDocument.RootElement.GetProperty("hostWithheld").GetBoolean());

        using var report = await admin.Client.GetAsync("/api/admin/system/status/support-report", Ct);
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        Assert.StartsWith("text/markdown", report.Content.Headers.ContentType?.ToString(), StringComparison.Ordinal);
        var reportText = await report.Content.ReadAsStringAsync(Ct);
        Assert.False(string.IsNullOrWhiteSpace(reportText));

        AssertNoSecret(statusText, "status");
        AssertNoSecret(storageText, "storage");
        AssertNoSecret(reportText, "support report");
        var temp = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        Assert.DoesNotContain(temp, statusText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(temp, storageText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ATenantAdministratorWithoutThePlatformPermission_SeesTheTenantPartOnly()
    {
        await using var factory = new Factory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        var userName = $"tenantadmin-{Guid.NewGuid():N}"[..28];
        using var create = await admin.Client.PostAsJsonAsync(
            "/api/auth/profiles",
            new { userName, email = $"{userName}@example.test", displayName = userName, password = Password, profileIds = new[] { BuiltInAccessProfiles.AdministratorId } },
            Ct);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        using var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { tenantId = "default", identifier = userName, password = Password }, Ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var status = await client.GetAsync("/api/admin/system/status", Ct);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        var statusText = await status.Content.ReadAsStringAsync(Ct);
        using var statusDocument = JsonDocument.Parse(statusText);
        Assert.True(
            !statusDocument.RootElement.TryGetProperty("host", out var host) || host.ValueKind == JsonValueKind.Null,
            "the install-wide section must not reach a caller without lari.platform.view");

        using var storage = await client.GetAsync("/api/admin/system/storage", Ct);
        Assert.Equal(HttpStatusCode.OK, storage.StatusCode);
        var storageText = await storage.Content.ReadAsStringAsync(Ct);
        using var storageDocument = JsonDocument.Parse(storageText);
        Assert.True(storageDocument.RootElement.GetProperty("hostWithheld").GetBoolean());

        using var report = await client.GetAsync("/api/admin/system/status/support-report", Ct);
        var reportText = await report.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        AssertNoSecret(statusText, "status");
        AssertNoSecret(storageText, "storage");
        AssertNoSecret(reportText, "support report");
    }

    [Fact]
    public async Task AnAnonymousCaller_AndAPlainUser_AreRefused()
    {
        await using var factory = new Factory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        using var anonymous = factory.CreateClient();
        foreach (var path in new[] { "/api/admin/system/status", "/api/admin/system/storage", "/api/admin/system/status/support-report" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path, Ct)).StatusCode);
        }

        var userName = $"plain-{Guid.NewGuid():N}"[..28];
        using var create = await admin.Client.PostAsJsonAsync(
            "/api/auth/profiles",
            new { userName, email = $"{userName}@example.test", displayName = userName, password = Password, profileIds = new[] { BuiltInAccessProfiles.OperatorId } },
            Ct);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        using var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { tenantId = "default", identifier = userName, password = Password }, Ct);
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        foreach (var path in new[] { "/api/admin/system/status", "/api/admin/system/storage", "/api/admin/system/status/support-report" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path, Ct)).StatusCode);
        }
    }
}
