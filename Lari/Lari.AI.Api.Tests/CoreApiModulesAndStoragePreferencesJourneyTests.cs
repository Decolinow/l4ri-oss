using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Secrets.Ports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiModulesAndStoragePreferencesJourneyTests
{
    private const string Password = "Valid-password-42!";

    [Fact]
    public async Task ModuleEnablementAndSecretConfigurationAreTenantScopedOverHttp()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        using var anonymous = factory.CreateClient();
        using var viewer = await CreateViewerAsync(factory, tenantA.Client, tenantA.TenantId);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var anonymousList = await anonymous.GetAsync("/api/admin/modules", cancellationToken);
        using var viewerList = await viewer.GetAsync("/api/admin/modules", cancellationToken);
        using var viewerUpdate = await viewer.PutAsJsonAsync(
            "/api/admin/modules/openrouter", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousList.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerList.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerUpdate.StatusCode);

        using var modulesAResponse = await tenantA.Client.GetAsync("/api/admin/modules", cancellationToken);
        using var modulesBResponse = await tenantB.Client.GetAsync("/api/admin/modules", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, modulesAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, modulesBResponse.StatusCode);
        using var modulesA = JsonDocument.Parse(await modulesAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var modulesB = JsonDocument.Parse(await modulesBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.False(Module(modulesA.RootElement, "openrouter").GetProperty("isEnabled").GetBoolean());
        Assert.False(Module(modulesB.RootElement, "openrouter").GetProperty("isEnabled").GetBoolean());

        using var enableA = await tenantA.Client.PutAsJsonAsync(
            "/api/admin/modules/openrouter", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
        using var enabledModulesAResponse = await tenantA.Client.GetAsync(
            "/api/admin/modules", cancellationToken);
        using var modulesBAfterEnableResponse = await tenantB.Client.GetAsync(
            "/api/admin/modules", cancellationToken);
        using var enabledModulesA = JsonDocument.Parse(
            await enabledModulesAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var modulesBAfterEnable = JsonDocument.Parse(
            await modulesBAfterEnableResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.True(Module(enabledModulesA.RootElement, "openrouter").GetProperty("isEnabled").GetBoolean());
        Assert.False(Module(modulesBAfterEnable.RootElement, "openrouter").GetProperty("isEnabled").GetBoolean());

        using var providersAResponse = await tenantA.Client.GetAsync(
            "/api/admin/agent-providers", cancellationToken);
        using var providersBResponse = await tenantB.Client.GetAsync(
            "/api/admin/agent-providers", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, providersAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, providersBResponse.StatusCode);
        using var providersA = JsonDocument.Parse(await providersAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var providersB = JsonDocument.Parse(await providersBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Contains(providersA.RootElement.EnumerateArray(), provider =>
            provider.GetProperty("name").GetString() == "OpenRouter");
        Assert.DoesNotContain(providersB.RootElement.EnumerateArray(), provider =>
            provider.GetProperty("name").GetString() == "OpenRouter");

        const string secretA = "openrouter-tenant-a-secret-1234";
        const string secretB = "openrouter-tenant-b-secret-5678";
        using var setSecretA = await tenantA.Client.PutAsJsonAsync(
            "/api/admin/modules/openrouter/parameters/ApiKey",
            new { value = secretA },
            cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, setSecretA.StatusCode);

        var moduleConfig = factory.Services.GetRequiredService<IModuleConfigStore>();
        var encryptedA = await moduleConfig.GetAsync(
            tenantA.TenantId, "openrouter", "ApiKey", cancellationToken);
        Assert.NotNull(encryptedA);
        Assert.True(encryptedA!.IsSecret);
        Assert.DoesNotContain(secretA, encryptedA.Value, StringComparison.Ordinal);
        var separator = encryptedA.Value.IndexOf('.', StringComparison.Ordinal);
        Assert.True(separator > 0, "The stored module secret should include its IV and ciphertext.");
        Assert.Equal(
            secretA,
            factory.Services.GetRequiredService<ISecretEncryptionService>().Decrypt(
                encryptedA.Value[(separator + 1)..], encryptedA.Value[..separator]));
        await AssertApiKeyIsMaskedAsync(tenantA.Client, cancellationToken);

        var tenantBApiKeyBeforeSet = await ApiKeyValueAsync(tenantB.Client, cancellationToken);
        Assert.Null(tenantBApiKeyBeforeSet);
        using var setSecretB = await tenantB.Client.PutAsJsonAsync(
            "/api/admin/modules/openrouter/parameters/ApiKey",
            new { value = secretB },
            cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, setSecretB.StatusCode);
        var encryptedB = await moduleConfig.GetAsync(
            tenantB.TenantId, "openrouter", "ApiKey", cancellationToken);
        Assert.NotNull(encryptedB);
        Assert.True(encryptedB!.IsSecret);
        Assert.DoesNotContain(secretB, encryptedB.Value, StringComparison.Ordinal);
        Assert.Equal(secretA, DecryptModuleSecret(factory, encryptedA));
        Assert.Equal(secretB, DecryptModuleSecret(factory, encryptedB));
        await AssertApiKeyIsMaskedAsync(tenantB.Client, cancellationToken);
    }

    [Fact]
    public async Task StoragePreferencesSupportAuthorizedTenantScopedCrudOverHttp()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        using var anonymous = factory.CreateClient();
        using var viewer = await CreateViewerAsync(factory, tenantA.Client, tenantA.TenantId);
        var cancellationToken = TestContext.Current.CancellationToken;
        const string usage = "channel-media";

        using var anonymousList = await anonymous.GetAsync(
            "/api/admin/storage/preferences", cancellationToken);
        using var viewerList = await viewer.GetAsync(
            "/api/admin/storage/preferences", cancellationToken);
        using var viewerWrite = await viewer.PutAsJsonAsync(
            $"/api/admin/storage/preferences/{usage}",
            new { providerName = "storage-local" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousList.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerList.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerWrite.StatusCode);

        using var setA = await tenantA.Client.PutAsJsonAsync(
            $"/api/admin/storage/preferences/{usage}",
            new { providerName = "storage-local" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, setA.StatusCode);
        using var hiddenFromB = await tenantB.Client.GetAsync(
            $"/api/admin/storage/preferences/{usage}", cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, hiddenFromB.StatusCode);

        var preferenceStore = factory.Services.GetRequiredService<IStoragePreferenceStore>();
        var preferenceA = await preferenceStore.GetAsync(tenantA.TenantId, usage, cancellationToken);
        Assert.NotNull(preferenceA);
        Assert.Equal("storage-local", preferenceA!.ProviderName);

        using var invalidProvider = await tenantB.Client.PutAsJsonAsync(
            $"/api/admin/storage/preferences/{usage}",
            new { providerName = "storage-not-registered" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalidProvider.StatusCode);
        Assert.Null(await preferenceStore.GetAsync(tenantB.TenantId, usage, cancellationToken));

        using var setB = await tenantB.Client.PutAsJsonAsync(
            $"/api/admin/storage/preferences/{usage}",
            new { providerName = "storage-local" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, setB.StatusCode);
        var preferenceB = await preferenceStore.GetAsync(tenantB.TenantId, usage, cancellationToken);
        Assert.NotNull(preferenceB);
        Assert.Equal("storage-local", preferenceB!.ProviderName);

        using var deleteB = await tenantB.Client.DeleteAsync(
            $"/api/admin/storage/preferences/{usage}", cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteB.StatusCode);
        Assert.NotNull(await preferenceStore.GetAsync(tenantA.TenantId, usage, cancellationToken));
        using var stillExistsA = await tenantA.Client.GetAsync(
            $"/api/admin/storage/preferences/{usage}", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, stillExistsA.StatusCode);

        using var deleteA = await tenantA.Client.DeleteAsync(
            $"/api/admin/storage/preferences/{usage}", cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteA.StatusCode);
        using var missingAfterDelete = await tenantA.Client.GetAsync(
            $"/api/admin/storage/preferences/{usage}", cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missingAfterDelete.StatusCode);
    }

    [Fact]
    public async Task DisabledEmbeddingModuleBlocksRagCollectionUntilEnabledOverHttp()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var collectionName = $"provider-gated-{Guid.NewGuid():N}";

        using var enableVector = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/in-memory-vector", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enableVector.StatusCode);

        using var modulesResponse = await tenant.Client.GetAsync("/api/admin/modules", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, modulesResponse.StatusCode);
        using var modules = JsonDocument.Parse(await modulesResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.False(Module(modules.RootElement, "openrouter").GetProperty("isEnabled").GetBoolean());

        using var rejectedCreate = await tenant.Client.PostAsJsonAsync(
            "/api/admin/rag/collections",
            new
            {
                name = collectionName,
                description = "A collection pinned to a disabled provider must not be created.",
                embeddingDimensions = (int?)null,
                isEnabled = true,
                embeddingModuleName = "openrouter",
                embeddingModel = "openai/text-embedding-3-small"
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, rejectedCreate.StatusCode);
        using (var problem = JsonDocument.Parse(await rejectedCreate.Content.ReadAsStringAsync(cancellationToken)))
        {
            Assert.Equal("Module Not Enabled", problem.RootElement.GetProperty("title").GetString());
            Assert.Equal("openrouter", problem.RootElement.GetProperty("moduleName").GetString());
        }

        using var listAfterRejection = await tenant.Client.GetAsync(
            "/api/admin/rag/collections", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, listAfterRejection.StatusCode);
        var rejectedList = await listAfterRejection.Content.ReadAsStringAsync(cancellationToken);
        Assert.DoesNotContain(collectionName, rejectedList, StringComparison.Ordinal);

        using var enableOpenRouter = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/openrouter", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enableOpenRouter.StatusCode);
        using var successfulCreate = await tenant.Client.PostAsJsonAsync(
            "/api/admin/rag/collections",
            new
            {
                name = collectionName,
                description = "The same request succeeds after the provider is enabled.",
                embeddingDimensions = (int?)null,
                isEnabled = true,
                embeddingModuleName = "openrouter",
                embeddingModel = "openai/text-embedding-3-small"
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, successfulCreate.StatusCode);

        using var listAfterEnablement = await tenant.Client.GetAsync(
            "/api/admin/rag/collections", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, listAfterEnablement.StatusCode);
        var enabledList = await listAfterEnablement.Content.ReadAsStringAsync(cancellationToken);
        Assert.Contains(collectionName, enabledList, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequiredCategoryMustBeEnabledBeforeDependentModuleOverHttp()
    {
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services =>
            {
                services.AddSingleton(new ModuleDescriptor(
                    "test-streaming-sink", ModuleCategory.Streaming, "Test streaming sink")
                {
                    RequiredCategory = ModuleCategory.EventBus
                });
                services.AddSingleton(new ModuleDescriptor(
                    "test-event-bus", ModuleCategory.EventBus, "Test event bus"));
            }
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var enableWithoutDependency = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/test-streaming-sink", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, enableWithoutDependency.StatusCode);
        var conflictBody = await enableWithoutDependency.Content.ReadAsStringAsync(cancellationToken);
        Assert.Contains("EventBus", conflictBody, StringComparison.Ordinal);

        using var afterConflictResponse = await tenant.Client.GetAsync("/api/admin/modules", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, afterConflictResponse.StatusCode);
        using var afterConflict = JsonDocument.Parse(
            await afterConflictResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.False(Module(afterConflict.RootElement, "test-streaming-sink")
            .GetProperty("isEnabled").GetBoolean());

        using var enableDependency = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/test-event-bus", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enableDependency.StatusCode);
        using var enableDependent = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/test-streaming-sink", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enableDependent.StatusCode);

        using var finalModulesResponse = await tenant.Client.GetAsync("/api/admin/modules", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, finalModulesResponse.StatusCode);
        using var finalModules = JsonDocument.Parse(
            await finalModulesResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.True(Module(finalModules.RootElement, "test-event-bus").GetProperty("isEnabled").GetBoolean());
        Assert.True(Module(finalModules.RootElement, "test-streaming-sink").GetProperty("isEnabled").GetBoolean());
    }

    [Fact]
    public async Task CoreModuleCannotBeDisabledOverHttp()
    {
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services => services.AddSingleton(new ModuleDescriptor(
                "test-core-store", ModuleCategory.Persistence, "Test core store")
            {
                IsCore = true
            })
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var enableCore = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/test-core-store", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enableCore.StatusCode);
        using var rejectDisable = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/test-core-store", new { isEnabled = false }, cancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, rejectDisable.StatusCode);
        Assert.Contains(
            "cannot be disabled",
            await rejectDisable.Content.ReadAsStringAsync(cancellationToken),
            StringComparison.OrdinalIgnoreCase);

        using var modulesResponse = await tenant.Client.GetAsync("/api/admin/modules", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, modulesResponse.StatusCode);
        using var modules = JsonDocument.Parse(await modulesResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.True(Module(modules.RootElement, "test-core-store").GetProperty("isEnabled").GetBoolean());
    }

    [Fact]
    public async Task BackendBindingRejectsWrongCategoryOverHttpWithoutPersistingIt()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        const string bindingUrl = "/api/admin/modules/backend-bindings/VectorStorage/retrieval";

        using var rejectedBinding = await tenant.Client.PutAsJsonAsync(
            bindingUrl, new { moduleName = "openrouter" }, cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, rejectedBinding.StatusCode);
        Assert.Contains(
            "not a wired VectorStorage module",
            await rejectedBinding.Content.ReadAsStringAsync(cancellationToken),
            StringComparison.Ordinal);

        using var bindingsAfterRejectionResponse = await tenant.Client.GetAsync(
            "/api/admin/modules/backend-bindings", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, bindingsAfterRejectionResponse.StatusCode);
        using var bindingsAfterRejection = JsonDocument.Parse(
            await bindingsAfterRejectionResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Empty(bindingsAfterRejection.RootElement.GetProperty("bindings").EnumerateArray());

        using var validBinding = await tenant.Client.PutAsJsonAsync(
            bindingUrl, new { moduleName = "in-memory-vector" }, cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, validBinding.StatusCode);
        using var finalBindingsResponse = await tenant.Client.GetAsync(
            "/api/admin/modules/backend-bindings", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, finalBindingsResponse.StatusCode);
        using var finalBindings = JsonDocument.Parse(
            await finalBindingsResponse.Content.ReadAsStringAsync(cancellationToken));
        var binding = Assert.Single(finalBindings.RootElement.GetProperty("bindings").EnumerateArray());
        Assert.Equal("VectorStorage", binding.GetProperty("category").GetString());
        Assert.Equal("retrieval", binding.GetProperty("capability").GetString());
        Assert.Equal("in-memory-vector", binding.GetProperty("moduleName").GetString());
    }

    [Fact]
    public async Task ModulesPage_InMemoryDefaultHost_ReportsMemoryPersistenceAndNoRedisOrCoreModule()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var persistenceResponse = await tenant.Client.GetAsync("/api/admin/modules/persistence", cancellationToken);
        using var modulesResponse = await tenant.Client.GetAsync("/api/admin/modules", cancellationToken);

        Assert.Equal(HttpStatusCode.OK, persistenceResponse.StatusCode);
        using var persistence = JsonDocument.Parse(await persistenceResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal("memory", persistence.RootElement.GetProperty("backend").GetString());
        Assert.False(persistence.RootElement.GetProperty("isDurable").GetBoolean());
        using var modules = JsonDocument.Parse(await modulesResponse.Content.ReadAsStringAsync(cancellationToken));
        // Without ConnectionStrings:Redis the host wires no Redis module, and no module is core (required).
        Assert.DoesNotContain(modules.RootElement.EnumerateArray(), module =>
            module.GetProperty("name").GetString() == "redis");
        Assert.DoesNotContain(modules.RootElement.EnumerateArray(), module =>
            module.GetProperty("isCore").GetBoolean());
    }

    private static JsonElement Module(JsonElement modules, string moduleName)
        => Assert.Single(modules.EnumerateArray(), module =>
            string.Equals(module.GetProperty("name").GetString(), moduleName, StringComparison.OrdinalIgnoreCase));

    private static async Task AssertApiKeyIsMaskedAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(
            "/api/admin/modules/openrouter/parameters", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var apiKey = Assert.Single(payload.RootElement.GetProperty("parameters").EnumerateArray(), parameter =>
            parameter.GetProperty("name").GetString() == "ApiKey");
        Assert.True(apiKey.GetProperty("isSecret").GetBoolean());
        Assert.Equal("****", apiKey.GetProperty("value").GetString());
    }

    private static async Task<string?> ApiKeyValueAsync(
        HttpClient client,
        CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(
            "/api/admin/modules/openrouter/parameters", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var apiKey = Assert.Single(payload.RootElement.GetProperty("parameters").EnumerateArray(), parameter =>
            parameter.GetProperty("name").GetString() == "ApiKey");
        return apiKey.GetProperty("value").ValueKind == JsonValueKind.Null
            ? null
            : apiKey.GetProperty("value").GetString();
    }

    private static string DecryptModuleSecret(
        CoreApiFactory factory,
        Lari.AI.Core.Modules.Domain.ModuleConfigValue encrypted)
    {
        var separator = encrypted.Value.IndexOf('.', StringComparison.Ordinal);
        Assert.True(separator > 0, "The stored module secret should include its IV and ciphertext.");
        return factory.Services.GetRequiredService<ISecretEncryptionService>().Decrypt(
            encrypted.Value[(separator + 1)..], encrypted.Value[..separator]);
    }

    private static async Task<HttpClient> CreateViewerAsync(
        CoreApiFactory factory,
        HttpClient administrator,
        string tenantId)
    {
        var userName = $"modules-viewer-{Guid.NewGuid():N}"[..32];
        using var create = await administrator.PostAsJsonAsync(
            "/api/auth/profiles",
            new
            {
                userName,
                email = $"{userName}@example.test",
                displayName = userName,
                password = Password,
                profileIds = new[] { BuiltInAccessProfiles.ViewerId }
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var client = factory.CreateClient();
        try
        {
            using var login = await client.PostAsJsonAsync(
                "/api/auth/login",
                new { tenantId, identifier = userName, password = Password },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            using var payload = JsonDocument.Parse(await login.Content.ReadAsStringAsync(
                TestContext.Current.CancellationToken));
            var token = payload.RootElement.GetProperty("accessToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));
            client.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
