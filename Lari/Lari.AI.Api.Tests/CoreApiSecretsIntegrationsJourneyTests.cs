using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Secrets.Ports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiSecretsIntegrationsJourneyTests
{
    private const string SecretKey = "tenant-api-token";
    private const string SecretA = "tenant-a-secret-value-1234";
    private const string SecretB = "tenant-b-secret-value-5678";
    private const string ApiHeaderSecret = "Bearer api-test-secret-value-1234";
    private const string McpEnvironmentValue = "mcp-test-environment-value-5678";

    [Fact]
    public async Task SecretsAndManagedIntegrationsAreAuthorizedTenantScopedAndMasked()
    {
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?> { ["Integrations:Mcp:AllowedCommands:0"] = "not-launched-by-admin-api-tests" }
        };
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        using var anonymous = factory.CreateClient();
        using var viewer = await CreateViewerAsync(factory, tenantA.Client);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var anonymousSecrets = await anonymous.GetAsync("/api/admin/secrets", cancellationToken);
        using var viewerSecrets = await viewer.GetAsync("/api/admin/secrets", cancellationToken);
        using var anonymousIntegrations = await anonymous.GetAsync(
            "/api/admin/integrations/api-tools",
            cancellationToken);
        using var viewerIntegrations = await viewer.GetAsync(
            "/api/admin/integrations/api-tools",
            cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousSecrets.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerSecrets.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousIntegrations.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerIntegrations.StatusCode);

        using var setA = await tenantA.Client.PostAsJsonAsync(
            "/api/admin/secrets",
            new { key = SecretKey, value = SecretA },
            cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, setA.StatusCode);

        var secretStore = factory.Services.GetRequiredService<ISecretStore>();
        var persistedA = await secretStore.GetAsync(tenantA.TenantId, SecretKey, cancellationToken);
        Assert.NotNull(persistedA);
        Assert.DoesNotContain(SecretA, persistedA!.EncryptedValue, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretA, persistedA.Iv, StringComparison.Ordinal);

        using var secretListAResponse = await tenantA.Client.GetAsync("/api/admin/secrets", cancellationToken);
        using var secretListBResponse = await tenantB.Client.GetAsync("/api/admin/secrets", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, secretListAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secretListBResponse.StatusCode);
        using var secretListA = JsonDocument.Parse(await secretListAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var secretListB = JsonDocument.Parse(await secretListBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(new[] { SecretKey }, secretListA.RootElement.EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.Empty(secretListB.RootElement.EnumerateArray());
        Assert.DoesNotContain(SecretA, secretListA.RootElement.GetRawText(), StringComparison.Ordinal);

        using var setB = await tenantB.Client.PostAsJsonAsync(
            "/api/admin/secrets",
            new { key = SecretKey, value = SecretB },
            cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, setB.StatusCode);
        using var deleteA = await tenantA.Client.DeleteAsync(
            $"/api/admin/secrets/{SecretKey}",
            cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteA.StatusCode);
        Assert.Null(await secretStore.GetAsync(tenantA.TenantId, SecretKey, cancellationToken));
        var persistedB = await secretStore.GetAsync(tenantB.TenantId, SecretKey, cancellationToken);
        Assert.NotNull(persistedB);
        Assert.Equal(
            SecretB,
            factory.Services.GetRequiredService<ISecretEncryptionService>()
                .Decrypt(persistedB!.EncryptedValue, persistedB.Iv));

        var apiToolRequestA = ApiToolRequest("invoice-read", ApiHeaderSecret);
        using var createApiTool = await tenantA.Client.PostAsJsonAsync(
            "/api/admin/integrations/api-tools",
            apiToolRequestA,
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createApiTool.StatusCode);
        using var createdApiTool = JsonDocument.Parse(await createApiTool.Content.ReadAsStringAsync(cancellationToken));
        var apiToolId = createdApiTool.RootElement.GetProperty("id").GetGuid();
        var initiallyMaskedHeader = HeaderValue(createdApiTool.RootElement, "headers", "Authorization")
            ?? throw new InvalidOperationException("The API tool response omitted its Authorization header.");
        Assert.NotEqual(ApiHeaderSecret, initiallyMaskedHeader);
        Assert.DoesNotContain(ApiHeaderSecret, createdApiTool.RootElement.GetRawText(), StringComparison.Ordinal);

        using var apiToolsBResponse = await tenantB.Client.GetAsync(
            "/api/admin/integrations/api-tools",
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, apiToolsBResponse.StatusCode);
        using var apiToolsB = JsonDocument.Parse(await apiToolsBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Empty(apiToolsB.RootElement.EnumerateArray());

        using var crossTenantUpdate = await tenantB.Client.PutAsJsonAsync(
            $"/api/admin/integrations/api-tools/{apiToolId}",
            ApiToolRequest("invoice-read", initiallyMaskedHeader),
            cancellationToken);
        using var crossTenantDelete = await tenantB.Client.DeleteAsync(
            $"/api/admin/integrations/api-tools/{apiToolId}",
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, crossTenantUpdate.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, crossTenantDelete.StatusCode);

        using var updateApiTool = await tenantA.Client.PutAsJsonAsync(
            $"/api/admin/integrations/api-tools/{apiToolId}",
            ApiToolRequest("invoice-read", initiallyMaskedHeader, description: "Updated description"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateApiTool.StatusCode);
        using var updatedApiTool = JsonDocument.Parse(await updateApiTool.Content.ReadAsStringAsync(cancellationToken));
        // The credential header was moved into a secret when the tool was first read (this update). The stale masked
        // value that the client sent back was not stored in its place, and no value appears in the response.
        Assert.Null(HeaderValue(updatedApiTool.RootElement, "headers", "Authorization"));
        var migratedAuthentication = updatedApiTool.RootElement.GetProperty("authentication");
        Assert.False(string.IsNullOrWhiteSpace(migratedAuthentication.GetProperty("secretKey").GetString()));
        Assert.DoesNotContain(ApiHeaderSecret, updatedApiTool.RootElement.GetRawText(), StringComparison.Ordinal);

        var mcpRequestA = McpRequest("inventory-mcp", McpEnvironmentValue);
        using var createMcp = await tenantA.Client.PostAsJsonAsync(
            "/api/admin/integrations/mcp-servers",
            mcpRequestA,
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createMcp.StatusCode);
        using var createdMcp = JsonDocument.Parse(await createMcp.Content.ReadAsStringAsync(cancellationToken));
        var mcpServerId = createdMcp.RootElement.GetProperty("id").GetGuid();
        var initiallyMaskedEnvironment = HeaderValue(createdMcp.RootElement, "environmentVariables", "FEATURE_FLAG")
            ?? throw new InvalidOperationException("The MCP server response omitted its environment variable.");
        Assert.NotEqual(McpEnvironmentValue, initiallyMaskedEnvironment);
        Assert.DoesNotContain(McpEnvironmentValue, createdMcp.RootElement.GetRawText(), StringComparison.Ordinal);

        using var mcpServersBResponse = await tenantB.Client.GetAsync(
            "/api/admin/integrations/mcp-servers",
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, mcpServersBResponse.StatusCode);
        using var mcpServersB = JsonDocument.Parse(await mcpServersBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Empty(mcpServersB.RootElement.EnumerateArray());

        using var crossTenantMcpUpdate = await tenantB.Client.PutAsJsonAsync(
            $"/api/admin/integrations/mcp-servers/{mcpServerId}",
            McpRequest("inventory-mcp", initiallyMaskedEnvironment),
            cancellationToken);
        using var crossTenantMcpDelete = await tenantB.Client.DeleteAsync(
            $"/api/admin/integrations/mcp-servers/{mcpServerId}",
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, crossTenantMcpUpdate.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, crossTenantMcpDelete.StatusCode);

        using var updateMcp = await tenantA.Client.PutAsJsonAsync(
            $"/api/admin/integrations/mcp-servers/{mcpServerId}",
            McpRequest("inventory-mcp", initiallyMaskedEnvironment),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateMcp.StatusCode);
        using var updatedMcp = JsonDocument.Parse(await updateMcp.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(
            initiallyMaskedEnvironment,
            HeaderValue(updatedMcp.RootElement, "environmentVariables", "FEATURE_FLAG"));
    }

    private static object ApiToolRequest(
        string name,
        string authorizationHeader,
        string description = "Read invoice data")
        => new
        {
            name,
            description,
            httpMethod = "GET",
            endpointTemplate = "https://example.test/invoices",
            bodyTemplate = (string?)null,
            contentType = "application/json",
            headers = new Dictionary<string, string>
            {
                ["Authorization"] = authorizationHeader
            },
            parameters = Array.Empty<object>(),
            isEnabled = true,
            risk = 0,
            requiresApproval = false,
            requiredRoles = Array.Empty<string>(),
            requiredPermissions = Array.Empty<string>(),
            timeoutSeconds = 10
        };

    private static object McpRequest(string name, string environmentValue)
        => new
        {
            name,
            command = "not-launched-by-admin-api-tests",
            arguments = "",
            workingDirectory = (string?)null,
            isEnabled = true,
            environmentVariables = new Dictionary<string, string>
            {
                ["FEATURE_FLAG"] = environmentValue
            }
        };

    private static async Task<HttpClient> CreateViewerAsync(
        CoreApiFactory factory,
        HttpClient administrator)
    {
        var userName = $"integration-viewer-{Guid.NewGuid():N}"[..32];
        using var create = await administrator.PostAsJsonAsync(
            "/api/auth/profiles",
            new
            {
                userName,
                email = $"{userName}@example.test",
                displayName = userName,
                password = "Valid-password-42!",
                profileIds = new[] { BuiltInAccessProfiles.ViewerId }
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var client = factory.CreateClient();
        try
        {
            using var login = await client.PostAsJsonAsync(
                "/api/auth/login",
                new { tenantId = "default", identifier = userName, password = "Valid-password-42!" },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            using var result = JsonDocument.Parse(await login.Content.ReadAsStringAsync(
                TestContext.Current.CancellationToken));
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer",
                result.RootElement.GetProperty("accessToken").GetString());
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static string? HeaderValue(JsonElement record, string objectName, string key)
        => record.GetProperty(objectName)
            .EnumerateObject()
            .Where(property => property.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
            .Select(property => property.Value.GetString())
            .SingleOrDefault();
}
