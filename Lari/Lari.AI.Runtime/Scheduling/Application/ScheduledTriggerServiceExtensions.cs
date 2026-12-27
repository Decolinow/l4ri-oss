using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Runtime.Scheduling.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Runtime.Scheduling.Application;

/// <summary>Registers the scheduled trigger services.</summary>
public static class ScheduledTriggerServiceExtensions
{
    /// <summary>
    /// Registers the cross-cutting scheduled-trigger dispatcher. Trigger
    /// implementations are registered separately by their owning modules.
    /// </summary>
    public static IServiceCollection AddScheduledTriggerDispatcher(
        this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IScheduledTriggerRunStore, InMemoryScheduledTriggerRunStore>();
        services.TryAddSingleton(new ScheduledTriggerDispatchOptions());
        services.AddHostedService<ScheduledTriggerDispatchService>();
        return services;
    }
}
