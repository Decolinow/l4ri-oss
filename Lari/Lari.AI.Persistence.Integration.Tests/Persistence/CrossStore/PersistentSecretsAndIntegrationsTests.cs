using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Persistence.MongoDB.Integrations;
using Lari.AI.Persistence.MongoDB.Secrets;
using Lari.AI.Runtime.Integrations.Application;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.Extensions.Configuration;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The admin API tests use process-local stores for deterministic HTTP journeys.
/// These adapter checks separately prove that the available durable secret and
/// integration catalogs preserve tenant scoping after their store objects are
/// reconstructed around the same backing service.
/// </summary>
public sealed class PersistentSecretsAndIntegrationsTests
{
    [Fact]
    public async Task MongoEmbeddingPricingOverridesSurviveReconstructionAndRetainAdminEditsOverConfigurationSeeds()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_embedding_pricing"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["EmbeddingPricing:Overrides:0:Provider"] = "OpenAI",
                    ["EmbeddingPricing:Overrides:0:ModelName"] = "text-embedding-3-small",
                    ["EmbeddingPricing:Overrides:0:PricePer1M"] = "0.02",
                    ["EmbeddingPricing:Overrides:0:Currency"] = "USD"
                })
                .Build();
            var configuredSeed = Assert.Single(EmbeddingPricingBinder.BindOverrides(configuration));

            var initialStore = new MongoEmbeddingPricingOverrideStore(database!, [configuredSeed]);
            await initialStore.MigrateAsync(cancellationToken);
            var insertedSeed = await initialStore.GetAsync(configuredSeed.Id, cancellationToken);
            Assert.Equal("config", insertedSeed?.UpdatedBy);
            Assert.Equal(0.02m, insertedSeed?.PricePer1M);

            var adminEdit = insertedSeed! with
            {
                PricePer1M = 0.17m,
                Currency = "EUR",
                UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(1),
                UpdatedBy = "admin-user"
            };
            await initialStore.UpsertAsync(adminEdit, cancellationToken);

            var reconstructedSeeds = EmbeddingPricingBinder.BindOverrides(configuration);
            Assert.Equal(configuredSeed.Id, Assert.Single(reconstructedSeeds).Id);
            var reconstructedStore = new MongoEmbeddingPricingOverrideStore(database!, reconstructedSeeds);
            await reconstructedStore.MigrateAsync(cancellationToken);

            var reloaded = await reconstructedStore.GetAsync(configuredSeed.Id, cancellationToken);
            Assert.Equal(0.17m, reloaded?.PricePer1M);
            Assert.Equal("EUR", reloaded?.Currency);
            Assert.Equal("admin-user", reloaded?.UpdatedBy);
            Assert.Single(await reconstructedStore.ListAsync(cancellationToken));

            var casingCollision = adminEdit with
            {
                Id = Guid.CreateVersion7(),
                Provider = "openai",
                ModelName = "TEXT-EMBEDDING-3-SMALL"
            };
            await Assert.ThrowsAsync<MongoWriteException>(() =>
                reconstructedStore.UpsertAsync(casingCollision, cancellationToken));

            Assert.True(await reconstructedStore.DeleteAsync(configuredSeed.Id, cancellationToken));
            Assert.False(await reconstructedStore.DeleteAsync(configuredSeed.Id, cancellationToken));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database!, cancellationToken);
        }
    }

    [Fact]
    public async Task MongoSecretsAndIntegrationsSurviveStoreReconstructionAndRemainTenantScoped()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_sensitivecatalog"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            var initialSecretStore = new MongoSecretStore(database!);
            await initialSecretStore.MigrateAsync(cancellationToken);
            var secretA = new SecretRecord(
                "tenant-a", "api-token", "encrypted-a", "iv-a", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            var secretB = secretA with { TenantId = "tenant-b", EncryptedValue = "encrypted-b", Iv = "iv-b" };
            await initialSecretStore.UpsertAsync(secretA, cancellationToken);
            await initialSecretStore.UpsertAsync(secretB, cancellationToken);

            var reconstructedSecretStore = new MongoSecretStore(database!);
            var reloadedSecret = await reconstructedSecretStore.GetAsync(
                "tenant-a", "api-token", cancellationToken);
            Assert.Equal("encrypted-a", reloadedSecret?.EncryptedValue);
            Assert.Equal("iv-a", reloadedSecret?.Iv);
            Assert.Equal(
                new[] { "api-token" },
                (await reconstructedSecretStore.ListAsync("tenant-a", cancellationToken))
                    .Select(secret => secret.Key)
                    .ToArray());
            Assert.True(await reconstructedSecretStore.DeleteAsync(
                "tenant-a", "api-token", cancellationToken));
            Assert.Equal(
                "encrypted-b",
                (await reconstructedSecretStore.GetAsync("tenant-b", "api-token", cancellationToken))?.EncryptedValue);

            var initialCatalog = new MongoIntegrationCatalogStore(database!);
            await initialCatalog.MigrateAsync(cancellationToken);
            var management = new DefaultIntegrationManagementService(initialCatalog);
            var apiTool = await management.CreateApiToolAsync(
                "tenant-a",
                ApiToolCommand("mongo-api", "mongo-integration-secret-1234"),
                cancellationToken);
            var mcpServer = await management.CreateMcpServerAsync(
                "tenant-a",
                McpServerCommand("mongo-mcp"),
                cancellationToken);

            var reconstructedCatalog = new MongoIntegrationCatalogStore(database!);
            var reloadedApiTool = await reconstructedCatalog.GetApiToolAsync(
                apiTool.Id, "tenant-a", cancellationToken);
            var reloadedMcpServer = await reconstructedCatalog.GetMcpServerAsync(
                mcpServer.Id, "tenant-a", cancellationToken);
            Assert.Equal("mongo-integration-secret-1234", reloadedApiTool?.Headers["Authorization"]);
            Assert.Equal("mongo-mcp", reloadedMcpServer?.Name);
            Assert.Null(await reconstructedCatalog.GetApiToolAsync(
                apiTool.Id, "tenant-b", cancellationToken));
            Assert.Null(await reconstructedCatalog.GetMcpServerAsync(
                mcpServer.Id, "tenant-b", cancellationToken));
            Assert.Empty(await reconstructedCatalog.ListApiToolsAsync("tenant-b", cancellationToken));
            Assert.Empty(await reconstructedCatalog.ListMcpServersAsync("tenant-b", cancellationToken));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database!, cancellationToken);
        }
    }

    private static SaveApiToolCommand ApiToolCommand(string name, string secret)
        => new(
            name,
            "Integration persistence test tool",
            "GET",
            "https://example.test/resource",
            BodyTemplate: null,
            ContentType: "application/json",
            Headers: new Dictionary<string, string> { ["Authorization"] = secret },
            Parameters: [],
            IsEnabled: true,
            Risk: ToolRisk.ReadOnly,
            RequiresApproval: false,
            RequiredRoles: [],
            RequiredPermissions: [],
            TimeoutSeconds: 10);

    private static SaveMcpServerCommand McpServerCommand(string name)
        => new(name, "not-launched-by-persistence-test", "", null, IsEnabled: true)
        {
            EnvironmentVariables = new Dictionary<string, string> { ["FEATURE_FLAG"] = "on" }
        };
}
