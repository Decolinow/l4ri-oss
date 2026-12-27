using Lari.AI.Core.Plans.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Persistence.PostgreSql.Plans;

/// <summary>Registration of the PostgreSQL plan stores.</summary>
public static class PostgresPlanServiceExtensions
{
    /// <summary>
    /// Registers the PostgreSQL plan and settings stores; they win over the in-memory ones in either call order. Requires the
    /// <c>NpgsqlDataSource</c> that <c>AddLariPostgresPersistence</c> registers.
    /// </summary>
    public static IServiceCollection AddLariPlanPostgresStores(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IWorkPlanStore, PostgresWorkPlanStore>();
        services.AddSingleton<IPlanSettingsStore, PostgresPlanSettingsStore>();
        return services;
    }
}
