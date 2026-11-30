using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Shared.Concurrency;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composes the process-local distributed-lock fallback.</summary>
public static class NoOpDistributedLockServiceExtensions
{
    /// <summary>
    /// Adds <see cref="NoOpDistributedLockService"/> unless the host has selected
    /// another <see cref="IDistributedLockService"/> implementation.
    /// </summary>
    public static IServiceCollection AddLariNoOpDistributedLockService(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IDistributedLockService, NoOpDistributedLockService>();
        return services;
    }
}
