using Lari.AI.Core.Plans.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Runtime.Plans.InMemory;

/// <summary>Registration of the in-memory plan stores.</summary>
public static class InMemoryPlanServiceExtensions
{
    /// <summary>Registers the in-memory plan and settings stores unless durable ones are already registered.</summary>
    public static IServiceCollection AddLariPlanInMemoryStores(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IWorkPlanStore, InMemoryWorkPlanStore>();
        services.TryAddSingleton<IPlanSettingsStore, InMemoryPlanSettingsStore>();
        return services;
    }
}
