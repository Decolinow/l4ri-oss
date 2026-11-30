using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Runtime.Modules.DependencyInjection;

/// <summary>Puts the short-lived read cache in front of the registered module enablement and configuration stores.</summary>
public static class ModuleStoreCachingExtensions
{
    /// <summary>
    /// Wraps the <see cref="IModuleEnablementStore"/> and <see cref="IModuleConfigStore"/> that are registered at this point with a
    /// read cache (<see cref="CachingModuleEnablementStore"/>, <see cref="CachingModuleConfigStore"/>). Call it after the persistence
    /// adapter was registered: a store registered later replaces the wrapper (and is then not cached). A store that is not a singleton
    /// is left as it is. Calling it twice wraps once.
    /// The cache is per process. A write through this process evicts the tenant at once; a write on another replica is seen within
    /// <see cref="ModuleStoreCacheOptions.Ttl"/> (default 5 seconds), which is therefore also the longest a module disabled elsewhere keeps
    /// working here. <see cref="ModuleStoreCacheOptions.Enabled"/> = false (or a zero TTL) leaves the stores uncached.
    /// </summary>
    public static IServiceCollection AddLariModuleStoreCaching(
        this IServiceCollection services,
        Action<ModuleStoreCacheOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new ModuleStoreCacheOptions();
        configure?.Invoke(options);
        if (options.Ttl < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(configure), "The module store cache TTL cannot be negative.");
        }

        if (services.Any(descriptor => descriptor.ServiceType == typeof(ModuleStoreCacheMarker)))
        {
            return services;
        }

        services.AddSingleton<ModuleStoreCacheMarker>();
        services.RemoveAll<ModuleStoreCacheOptions>();
        services.AddSingleton(options);

        Wrap<IModuleEnablementStore>(
            services,
            (inner, provider) => new CachingModuleEnablementStore(inner, options.Ttl, provider.GetService<TimeProvider>()),
            options);
        Wrap<IModuleConfigStore>(
            services,
            (inner, provider) => new CachingModuleConfigStore(inner, options.Ttl, provider.GetService<TimeProvider>()),
            options);
        return services;
    }

    private static void Wrap<TStore>(
        IServiceCollection services,
        Func<TStore, IServiceProvider, TStore> decorate,
        ModuleStoreCacheOptions options)
        where TStore : class
    {
        var index = -1;
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(TStore) && services[i].ServiceKey is null)
            {
                index = i;
                break;
            }
        }

        if (index < 0 || services[index].Lifetime != ServiceLifetime.Singleton)
        {
            return;
        }

        var original = services[index];
        services[index] = ServiceDescriptor.Singleton<TStore>(provider =>
        {
            var inner = original switch
            {
                { ImplementationInstance: { } instance } => (TStore)instance,
                { ImplementationFactory: { } factory } => (TStore)factory(provider),
                { ImplementationType: { } type } => (TStore)ActivatorUtilities.CreateInstance(provider, type),
                _ => throw new InvalidOperationException($"The registration of {typeof(TStore).Name} cannot be wrapped."),
            };
            return options.IsActive ? decorate(inner, provider) : inner;
        });
    }

    private sealed class ModuleStoreCacheMarker;
}
