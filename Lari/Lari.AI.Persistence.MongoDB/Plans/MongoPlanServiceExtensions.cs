using Lari.AI.Core.Plans.Ports;
using Lari.AI.Persistence.MongoDB.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Persistence.MongoDB.Plans;

/// <summary>Registration of the MongoDB plan stores.</summary>
public static class MongoPlanServiceExtensions
{
    /// <summary>
    /// Registers the MongoDB plan and settings stores; they win over the in-memory ones in either call order. Requires the
    /// database and the index migration that <c>AddLariMongoPersistence</c> registers.
    /// </summary>
    public static IServiceCollection AddLariPlanMongoStores(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddMongoStore<IWorkPlanStore, MongoWorkPlanStore>();
        services.AddMongoStore<IPlanSettingsStore, MongoPlanSettingsStore>();
        return services;
    }
}
