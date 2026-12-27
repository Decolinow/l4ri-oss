using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.MongoDB.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Persistence.MongoDB.Rag;

/// <summary>
/// DI registration extensions for the MongoDB RAG stores: the catalog and cleanup-task stores
/// (<see cref="AddLariMongoRagCatalogStore"/>) and the RAG policy store (<see cref="AddLariMongoRagPolicyStore"/>).
/// Both rely on an <c>IMongoDatabase</c> registered by the core MongoDB persistence package.
/// </summary>
public static class LariMongoRagExtensions
{
    /// <summary>
    /// Registers <see cref="IRagCatalogStore"/> and the durable cleanup-task store
    /// <see cref="IRagCleanupStore"/> (collection <c>rag_cleanup_tasks</c>) and <see cref="IRagSourceSettingsStore"/>
    /// (collections <c>rag_source_settings</c> and <c>rag_reference_only_documents</c>) backed by MongoDB. Requires
    /// <c>IMongoDatabase</c> to already be registered — call
    /// <c>AddLariMongoPersistence</c> (<c>Lari.AI.Persistence.MongoDB</c>)
    /// first.
    /// </summary>
    public static IServiceCollection AddLariMongoRagCatalogStore(this IServiceCollection services)
    {
        services.AddMongoStore<IRagCatalogStore, MongoRagCatalogStore>();
        services.AddMongoStore<IRagCleanupStore, MongoRagCleanupStore>();
        // Read by _id only, so there is no index migration to register.
        services.RemoveAll<IRagSourceSettingsStore>();
        services.AddSingleton<IRagSourceSettingsStore, MongoRagSourceSettingsStore>();

        // Declares the same indexes MongoRagCatalogStore creates via
        // IMongoCollectionMigration (run once, blocking, at host startup by
        // MongoIndexMigrationService — see Lari.AI.Persistence.MongoDB/Migrations).
        // This descriptor additionally feeds ModuleCollectionProvisioningService,
        // which re-provisions the same indexes in the background; that's a
        // cheap no-op in MongoDB, not a race, and keeps this module's
        // collection requirements visible through the module system too.
        services.AddSingleton(new ModuleDescriptor(
            "mongodb-rag", ModuleCategory.Persistence, "MongoDB RAG Catalog",
            "RAG collection/document catalog metadata storage.")
        {
            Collections =
            [
                new ModuleCollectionRequirement(
                    "rag_collections",
                    [
                        new ModuleIndexRequirement(
                            [new ModuleIndexField("TenantId"), new ModuleIndexField("Name")],
                            IsUnique: true)
                    ]),
                new ModuleCollectionRequirement(
                    "rag_documents",
                    [
                        new ModuleIndexRequirement(
                            [new ModuleIndexField("TenantId"), new ModuleIndexField("CollectionId")]),
                        new ModuleIndexRequirement(
                            [new ModuleIndexField("TenantId"), new ModuleIndexField("Status"), new ModuleIndexField("UpdatedAt")])
                    ]),
                new ModuleCollectionRequirement(
                    "rag_document_contents",
                    [
                        new ModuleIndexRequirement(
                            [new ModuleIndexField("TenantId"), new ModuleIndexField("CollectionId")])
                    ]),
                new ModuleCollectionRequirement(
                    "rag_cleanup_tasks",
                    [
                        new ModuleIndexRequirement(
                            [new ModuleIndexField("TenantId"), new ModuleIndexField("_id")],
                            IsUnique: true),
                        new ModuleIndexRequirement(
                            [new ModuleIndexField("TenantId"), new ModuleIndexField("CreatedAt")])
                    ])
            ]
        });

        return services;
    }

    /// <summary>
    /// Registers <see cref="IRagPolicyStore"/> (RAG policy templates bound to
    /// agents, collection <c>rag_policies</c>) backed by MongoDB. Requires
    /// <c>IMongoDatabase</c> to already be registered — call
    /// <c>AddLariMongoPersistence</c> first. It wins over the in-memory default
    /// of <c>AddLariInMemoryMemoryDefaults()</c> in either call order. The
    /// <c>rag_policies</c> index is created by the shared migration service, so
    /// no module descriptor is added (<c>mongodb-rag</c> belongs to
    /// <see cref="AddLariMongoRagCatalogStore"/>).
    /// </summary>
    public static IServiceCollection AddLariMongoRagPolicyStore(this IServiceCollection services)
    {
        services.AddMongoStore<IRagPolicyStore, MongoRagPolicyStore>();
        return services;
    }
}
