using Lari.AI.Social.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Social.Application;

/// <summary>
/// Registers provider status adapters so that several social packages can be added to one host.
/// </summary>
public static class ContentPublishingStatusAdapterRegistration
{
    /// <summary>
    /// Adds <typeparamref name="TAdapter"/> as one more <see cref="IContentPublishingStatusAdapter"/>. The adapter itself
    /// must be registered separately (typically as a typed HTTP client), because it is resolved from that registration.
    /// Calling this again for the same adapter type is a no-op. It also registers
    /// <see cref="CompositeContentPublishingStatusResolver"/> as <see cref="IContentPublishingStatusResolver"/> (once, and only
    /// when the host has not registered a resolver), so the resolver exists as soon as one social package is added.
    /// </summary>
    /// <remarks>
    /// <c>TryAddEnumerable</c> cannot be used with a factory descriptor: it compares implementation types and refuses
    /// a factory registered for the service type itself as indistinguishable.
    /// </remarks>
    public static IServiceCollection AddContentPublishingStatusAdapter<TAdapter>(this IServiceCollection services)
        where TAdapter : class, IContentPublishingStatusAdapter
    {
        ArgumentNullException.ThrowIfNull(services);

        // Every social package calls this, so a host that adds any of them gets the resolver that reconciliation jobs
        // ask. A resolver the host registered itself (before or after) is kept: TryAdd leaves it, and a later AddSingleton wins.
        services.TryAddSingleton<IContentPublishingStatusResolver, CompositeContentPublishingStatusResolver>();

        if (services.Any(descriptor => descriptor.ServiceType == typeof(StatusAdapterRegistered<TAdapter>)))
        {
            return services;
        }

        services.AddSingleton<StatusAdapterRegistered<TAdapter>>();
        services.AddSingleton<IContentPublishingStatusAdapter>(provider => provider.GetRequiredService<TAdapter>());
        return services;
    }

    private sealed class StatusAdapterRegistered<TAdapter>
    {
    }
}
