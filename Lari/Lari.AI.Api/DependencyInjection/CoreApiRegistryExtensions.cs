using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.MongoDB.Agents;
using Lari.AI.Persistence.MongoDB.Rag;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Api.DependencyInjection;

internal static class CoreApiRegistryExtensions
{
    /// <summary>
    /// Applies the shared tenant/module gates around the stores selected by the community API host.
    /// </summary>
    public static IServiceCollection AddLariApiModuleGatedRegistries(
        this IServiceCollection services,
        CoreApiPersistence persistence)
    {
        ArgumentNullException.ThrowIfNull(services);

        return services.AddLariModuleGatedRegistries(
            CreateAgentRegistryFactory(persistence),
            CreateRagCatalogStoreFactory(persistence));
    }

    internal static Func<IServiceProvider, IMutableAgentRegistry> CreateAgentRegistryFactory(
        CoreApiPersistence persistence)
        => persistence switch
        {
            CoreApiPersistence.Mongo => provider => provider.GetRequiredService<MongoAgentRegistry>(),
            CoreApiPersistence.PostgreSql => provider => provider.GetRequiredService<Lari.AI.Persistence.PostgreSql.Agents.PostgresAgentRegistry>(),
            _ => provider => provider.GetRequiredService<InMemoryAgentRegistry>()
        };

    internal static Func<IServiceProvider, IRagCatalogStore> CreateRagCatalogStoreFactory(
        CoreApiPersistence persistence)
        => persistence switch
        {
            CoreApiPersistence.Mongo => provider => provider.GetRequiredService<MongoRagCatalogStore>(),
            CoreApiPersistence.PostgreSql => provider => provider.GetRequiredService<Lari.AI.Persistence.PostgreSql.Retrieval.PostgresRagCatalogStore>(),
            _ => provider => provider.GetRequiredService<InMemoryRagCatalogStore>()
        };
}
