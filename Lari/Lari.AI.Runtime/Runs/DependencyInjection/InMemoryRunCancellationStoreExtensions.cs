using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers a process-local run cancellation store for single-node hosts.</summary>
public static class InMemoryRunCancellationStoreExtensions
{
    /// <summary>
    /// Adds the in-memory cancellation store unless the host selected a
    /// different implementation, such as a shared Redis store.
    /// </summary>
    public static IServiceCollection AddLariInMemoryRunCancellationStore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IRunCancellationStore, InMemoryRunCancellationStore>();
        return services;
    }
}
