using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.Samples.ControlPlaneHost.Bootstrap;

/// <summary>
/// Idempotent host bootstrap for the distributed demo topology
/// (the distribution contract §1): creates the
/// seeded tenants (<c>Distribution:SeedTenants</c>, default
/// <c>tenant-a,tenant-b</c>), enables every registered module for them, and
/// seeds one RAG collection + policy and one memory governance policy per
/// tenant — against the real configured stores (MongoDB/Qdrant when
/// configured, in-memory otherwise), so the same code path runs in a
/// local sample hosts and infra-free WebApplicationFactory tests.
/// </summary>
public static class ControlPlaneSeeder
{
    /// <summary>
    /// The seeded collection for a tenant is created under its friendly name
    /// (not <c>BuildVectorStoreName</c>'s tenant-hashed slug) so module-plane
    /// workers can reach the shared query-serving index through the real,
    /// unmodified <see cref="Lari.AI.Runtime.Retrieval.Application.DefaultRagService"/>,
    /// which resolves collections by friendly name. This is a deliberate demo
    /// simplification: the per-tenant uniqueness that production gets from the
    /// catalog's hashed <c>VectorStoreName</c> is expressed here as unique
    /// per-tenant collection names.
    /// </summary>
    public static async Task SeedAsync(IServiceProvider services, IConfiguration configuration)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("ControlPlaneSeeder");

        var tenantIds = (configuration.GetSection("Distribution:SeedTenants").Get<string[]>()
                ?? ["tenant-a", "tenant-b"])
            .Select(id => id.Trim())
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var moduleRegistry = services.GetRequiredService<IModuleRegistry>();
        var enablementStore = services.GetRequiredService<IModuleEnablementStore>();
        var tenantStore = services.GetRequiredService<ITenantStore>();
        var membershipStore = services.GetRequiredService<ITenantMembershipStore>();
        var ragPolicyStore = services.GetRequiredService<IRagPolicyStore>();
        var memoryPolicyStore = services.GetRequiredService<IMemoryPolicyStore>();
        var ragCatalog = services.GetRequiredService<IRagCatalogStore>();
        var vectorStore = services.GetRequiredService<IVectorStore>();

        var embeddingDimensions = configuration.GetValue("Rag:EmbeddingDimensions", 16);

        foreach (var tenantId in tenantIds)
        {
            // 1. Tenant + a demo administrator membership (only on first seed).
            if (await tenantStore.GetAsync(tenantId) is null)
            {
                var now = DateTimeOffset.UtcNow;
                await tenantStore.CreateAsync(new Tenant(
                    tenantId, tenantId, TenantStatus.Active, IsFirst: false, now, now));
                await membershipStore.UpsertAsync(new TenantMembership(
                    "demo-admin", tenantId, [], [], IsActive: true, now, now)
                {
                    ProfileIds = [BuiltInAccessProfiles.AdministratorId]
                });
                logger.LogInformation("Seeded tenant '{TenantId}'", tenantId);
            }

            // 2. Module enablement — demo simplification of R11: the
            //    two seeded tenants start with every registered module enabled,
            //    and an existing record (e.g. an admin's explicit choice) is
            //    never overwritten on a later restart.
            var alreadyDecided = (await enablementStore.ListAsync(tenantId))
                .Select(record => record.ModuleName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var module in moduleRegistry.ListRegistered())
            {
                if (!alreadyDecided.Contains(module.Name))
                {
                    await enablementStore.UpsertAsync(new ModuleEnablementRecord(
                        tenantId, module.Name, IsEnabled: true, DateTimeOffset.UtcNow, "system"));
                }
            }

            // 3. One RAG policy and one memory governance policy per tenant.
            if ((await ragPolicyStore.ListAsync(tenantId)).Count == 0)
            {
                await ragPolicyStore.UpsertAsync(RagPolicy.CreateDefault(
                    tenantId, "default-rag-policy", $"Default RAG policy for {tenantId}"));
            }

            await memoryPolicyStore.UpsertAsync(MemoryGovernancePolicy.CreateDefault(tenantId));

            // 4. One RAG collection per tenant, physically backed by the shared
            //    vector store (Qdrant or in-memory) under the friendly name.
            var collectionName = configuration[$"Distribution:SeedRagCollections:{tenantId}"]
                ?? $"{tenantId}-docs";

            var collections = await ragCatalog.ListCollectionsAsync(tenantId);
            if (collections.All(collection => !collection.Name.Equals(collectionName, StringComparison.OrdinalIgnoreCase)))
            {
                await vectorStore.CreateCollectionAsync(collectionName, embeddingDimensions);
                await ragCatalog.UpsertCollectionAsync(new RagCollectionRecord
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    Name = collectionName,
                    VectorStoreName = collectionName,
                    EmbeddingDimensions = embeddingDimensions,
                    IsEnabled = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
                logger.LogInformation("Seeded RAG collection '{Collection}' for tenant '{TenantId}'", collectionName, tenantId);
            }
        }
    }
}
