using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the default process-local run event bus.</summary>
public static class InMemoryRunEventBusExtensions
{
    /// <summary>
    /// Adds the in-memory run event bus when the host has not selected another
    /// implementation. When selected, also exposes its always-available module
    /// descriptor for informational module discovery.
    /// </summary>
    public static IServiceCollection AddLariInMemoryRunEventBus(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IRunEventBus, InMemoryRunEventBus>();

        var selectedBus = services.LastOrDefault(descriptor =>
            descriptor.ServiceType == typeof(IRunEventBus));
        if (selectedBus?.ImplementationType == typeof(InMemoryRunEventBus)
            && !services.Any(descriptor =>
                descriptor.ServiceType == typeof(ModuleDescriptor)
                && descriptor.ImplementationInstance is ModuleDescriptor module
                && module.Name == "in-memory-eventbus"))
        {
            services.AddSingleton(new ModuleDescriptor(
                "in-memory-eventbus", ModuleCategory.EventBus, "In-Memory Event Bus"));
        }

        return services;
    }
}
