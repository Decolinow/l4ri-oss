using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Lari.AI.Core.Runs.Ports;

namespace Lari.AI.Data.Streaming;

/// <summary>
/// Wires the low-level streaming pipeline abstractions (<see cref="ILariEventRouter"/>,
/// <see cref="LariEventStreamingObserver"/>). Use this when the host supplies
/// its own sinks and lifecycle. It registers no <c>ModuleDescriptor</c>.
/// </summary>
public static class LariStreamingExtensions
{
    /// <summary>
    /// Registers <see cref="StreamingOptions"/> with validation at host start (<see cref="StreamingOptionsValidator"/>), the <see cref="DefaultEventRouter"/> as <see cref="ILariEventRouter"/>
    /// and the <see cref="LariEventStreamingObserver"/>, each only if the host has not registered its own. It registers no sink and does not start the observer.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <returns>The same <paramref name="services"/>, for chaining.</returns>
    public static IServiceCollection AddLariEventStreaming(this IServiceCollection services)
    {
        services.AddOptions<StreamingOptions>().ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<StreamingOptions>, StreamingOptionsValidator>());
        services.TryAddSingleton<ILariEventRouter, DefaultEventRouter>();
        services.TryAddSingleton<LariEventStreamingObserver>();

        return services;
    }

    /// <summary>
    /// Registers the streaming pipeline (see <see cref="AddLariEventStreaming"/>) and an
    /// <see cref="IHostedService"/> that starts the <see cref="LariEventStreamingObserver"/> when the application
    /// host starts and stops it with the host. The host must also register an <see cref="IRunEventBus"/>; the observer
    /// resolves it when the host starts. Safe to call from several registrations (the persistent run history and each
    /// transport sink): a single hosted service is registered, and starting the observer twice is a no-op.
    /// </summary>
    public static IServiceCollection AddLariEventStreamingObserverHost(this IServiceCollection services)
    {
        services.AddLariEventStreaming();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, LariEventStreamingHostedService>());

        return services;
    }

    /// <summary>
    /// Adds the shared persistent run-history sink, its catch-all route, and
    /// an <see cref="IHostedService"/> that starts and stops the observer with
    /// the application host. The host must also register an <see cref="IRunEventBus"/>
    /// and <see cref="IAgentRunEventStore"/>. Calling this more than once
    /// does not duplicate the sink, route, observer, or hosted service.
    /// </summary>
    public static IServiceCollection AddLariPersistentRunEventHistoryStreaming(
        this IServiceCollection services)
    {
        services.AddLariEventStreamingObserverHost();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ILariEventSink, PersistentAgentRunEventSink>());
        services.PostConfigure<StreamingOptions>(options =>
        {
            if (!options.Routes.Any(route => string.Equals(
                    route.SinkName,
                    PersistentAgentRunEventSink.SinkName,
                    StringComparison.Ordinal)))
            {
                options.Routes.Add(new SinkRouteOptions { SinkName = PersistentAgentRunEventSink.SinkName });
            }
        });

        return services;
    }
}
