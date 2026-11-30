using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// Creates one authenticated administrator through the real community HTTP bootstrap
/// and login endpoints. Multiple instances can share one factory to exercise
/// tenant isolation against the same host and in-memory stores.
/// </summary>
internal sealed class CoreApiTestTenant : IAsyncDisposable
{
    private const string Password = "Valid-password-42!";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private CoreApiTestTenant(HttpClient client, string tenantId, string userName)
    {
        Client = client;
        TenantId = tenantId;
        UserName = userName;
    }

    public HttpClient Client { get; }
    public string TenantId { get; }
    public string UserName { get; }

    public static async Task<CoreApiTestTenant> CreateAsync(
        WebApplicationFactory<Program> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        const string effectiveTenantId = "default";
        var userName = Guid.NewGuid().ToString("N")[..24];
        var client = factory.CreateClient();

        try
        {
            var bootstrap = await client.PostAsJsonAsync(
                "/api/auth/bootstrap",
                new
                {
                    tenantId = effectiveTenantId,
                    userName,
                    email = $"{userName}@example.test",
                    displayName = userName,
                    password = Password
                },
                TestContext.Current.CancellationToken);
            bootstrap.EnsureSuccessStatusCode();

            var login = await client.PostAsJsonAsync(
                "/api/auth/login",
                new { tenantId = effectiveTenantId, identifier = userName, password = Password },
                TestContext.Current.CancellationToken);
            login.EnsureSuccessStatusCode();

            var payload = await login.Content.ReadFromJsonAsync<LoginResult>(
                JsonOptions,
                TestContext.Current.CancellationToken);
            if (string.IsNullOrWhiteSpace(payload?.AccessToken))
            {
                throw new InvalidOperationException("The OSS API login response did not contain an access token.");
            }

            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", payload.AccessToken);
            return new CoreApiTestTenant(client, effectiveTenantId, userName);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public static async Task<CoreApiTestTenant> CreateAdditionalAsync(
        WebApplicationFactory<Program> factory,
        CoreApiTestTenant tenantAdministrator)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(tenantAdministrator);

        var tenantId = $"core-test-{Guid.NewGuid():N}";
        var createTenant = await tenantAdministrator.Client.PostAsJsonAsync(
            "/api/admin/tenants",
            new { tenantId, displayName = tenantId },
            TestContext.Current.CancellationToken);
        createTenant.EnsureSuccessStatusCode();

        var enableMultiTenantMode = await tenantAdministrator.Client.PutAsJsonAsync(
            "/api/admin/tenants/mode",
            new { tenantMode = "MultiTenant" },
            TestContext.Current.CancellationToken);
        enableMultiTenantMode.EnsureSuccessStatusCode();

        var client = factory.CreateClient();
        try
        {
            var login = await client.PostAsJsonAsync(
                "/api/auth/login",
                new
                {
                    tenantId,
                    identifier = tenantAdministrator.UserName,
                    password = Password
                },
                TestContext.Current.CancellationToken);
            login.EnsureSuccessStatusCode();

            var payload = await login.Content.ReadFromJsonAsync<LoginResult>(
                JsonOptions,
                TestContext.Current.CancellationToken);
            if (string.IsNullOrWhiteSpace(payload?.AccessToken))
            {
                throw new InvalidOperationException("The OSS API login response did not contain an access token.");
            }

            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", payload.AccessToken);
            return new CoreApiTestTenant(client, tenantId, tenantAdministrator.UserName);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        Client.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed record LoginResult(string AccessToken);
}
