using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Hosting;

/// <summary>
/// Chooses where the counters of the saved long chat messages live (<c>Lari:Chat:QuotaStore</c>): in this process (<c>local</c>, the counters
/// of <c>usage.json</c>) or in the atomic quota store of the durable provider (<c>durable</c>), which every replica shares. <c>auto</c> picks
/// the durable store when the provider is MongoDB or PostgreSQL. Call it once, after the persistence provider and the agent execution runtime
/// registered. The replicated-mode validator refuses <c>local</c> next to other replicas.
/// </summary>
public static class LargeInputQuotaSelection
{
    /// <summary>Applies the selection described on the class; <c>durable</c> without a durable provider fails with a message naming the key.</summary>
    public static IServiceCollection AddLariApiLargeInputQuota(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var mode = ChatInputOptions.FromConfiguration(configuration).QuotaStore;
        var provider = CoreApiPersistenceSelection.ResolveProvider(configuration);
        var hasDurable = provider is CoreApiPersistence.Mongo or CoreApiPersistence.PostgreSql;
        var resolved = mode switch
        {
            LargeInputQuotaStoreMode.Auto => hasDurable ? LargeInputQuotaStoreMode.Durable : LargeInputQuotaStoreMode.Local,
            _ => mode,
        };

        if (resolved == LargeInputQuotaStoreMode.Durable)
        {
            if (!hasDurable)
            {
                throw new InvalidOperationException(
                    "Lari:Chat:QuotaStore is 'durable', but the persistence provider has no quota store: set Lari:Persistence:Provider to mongodb or postgresql, or use 'local' for one replica.");
            }

            // The provider registered its store; the runtime's in-process default only fills the slot when the provider has none.
            return services;
        }

        for (var index = services.Count - 1; index >= 0; index--)
        {
            if (services[index].ServiceType == typeof(ILargeInputQuotaStore))
            {
                services.RemoveAt(index);
            }
        }

        services.AddSingleton<ILargeInputQuotaStore>(sp => new LocalLargeInputQuotaStore(sp.GetRequiredService<IAgentWorkspaceDirectory>()));
        return services;
    }
}
