using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.MongoDB.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Persistence.MongoDB.Integrations;

/// <summary>
/// DI registration extensions for the optional MongoDB stores of this package: the managed integration catalog and MCP OAuth
/// store, the memory governance, job and embedding-state stores, and the memory policy-template and ranking-policy stores.
/// All of them require an <c>IMongoDatabase</c> already registered by the core MongoDB persistence package.
/// </summary>
public static class LariMongoIntegrationsExtensions
{
    /// <summary>
    /// Registers <see cref="IIntegrationCatalogStore"/> (managed API tools
    /// and MCP servers) backed by MongoDB. Requires <c>IMongoDatabase</c> to
    /// already be registered — call <c>AddLariMongoPersistence</c>
    /// (<c>Lari.AI.Persistence.MongoDB</c>) first.
    /// </summary>
    public static IServiceCollection AddLariMongoIntegrationCatalogStore(this IServiceCollection services)
    {
        services.AddMongoStore<IIntegrationCatalogStore, MongoIntegrationCatalogStore>();
        // The OAuth connections and pending attempts of remote MCP servers live next to the catalog (no token is stored here).
        services.AddMongoStore<Lari.AI.Core.Integrations.OAuth.IMcpOAuthStore, MongoMcpOAuthStore>();
        return services;
    }

    /// <summary>
    /// Registers <see cref="IMemoryPolicyStore"/> and
    /// <see cref="IMemoryAuditStore"/>, the memory graph and vector job stores and the embedding state store (governance and audit metadata
    /// <em>about</em> memory — not the memory records themselves, which
    /// live in the core <c>memories</c> collection via
    /// <c>MongoFullTextMemoryBackend</c>) backed by MongoDB.
    /// Requires <c>IMongoDatabase</c> to already be registered.
    /// </summary>
    public static IServiceCollection AddLariMongoMemoryGovernanceStores(this IServiceCollection services)
    {
        services.AddMongoStore<IMemoryPolicyStore, MongoMemoryPolicyStore>();
        services.AddMongoStore<IMemoryAuditStore, MongoMemoryAuditStore>();
        services.AddMongoStore<Lari.AI.Core.Memory.Graph.IMemoryGraphJobStore, MongoMemoryGraphJobStore>();
        services.AddMongoStore<Lari.AI.Core.Memory.Vector.IMemoryVectorJobStore, MongoMemoryVectorJobStore>();
        services.AddMongoStore<Lari.AI.Core.Memory.Vector.IMemoryEmbeddingStateStore, MongoMemoryEmbeddingStateStore>();
        return services;
    }

    /// <summary>
    /// Registers <see cref="IMemoryPolicyTemplateStore"/> (named memory policy
    /// templates, collection <c>memory_policy_templates</c>) and
    /// <see cref="IMemoryRankingPolicyStore"/> (tenant and agent ranking
    /// policies, collection <c>memory_ranking_policies</c>) backed by MongoDB.
    /// Requires <c>IMongoDatabase</c> to already be registered — call
    /// <c>AddLariMongoPersistence</c> first. The durable stores win over the
    /// in-memory defaults of <c>AddLariInMemoryMemoryDefaults()</c> in either
    /// call order.
    /// </summary>
    public static IServiceCollection AddLariMongoMemoryPolicyStores(this IServiceCollection services)
    {
        services.AddMongoStore<IMemoryPolicyTemplateStore, MongoMemoryPolicyTemplateStore>();
        services.AddMongoStore<IMemoryRankingPolicyStore, MongoMemoryRankingPolicyStore>();
        return services;
    }
}
