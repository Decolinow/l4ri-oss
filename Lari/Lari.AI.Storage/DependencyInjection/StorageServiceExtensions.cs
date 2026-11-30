using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Composition root for the shared <c>Lari.AI.Storage</c> capability area.
/// Registers the provider registry (aggregating every <c>IObjectStorage</c>
/// the provider packages self-register, each wrapped with its <c>BasePath</c>), the gated
/// usage resolver (which adds the tenant segment), and the layout guard that refuses to
/// start on a store whose layout does not fit the configuration. Storage
/// <em>providers</em> (e.g. <c>Lari.AI.Storage.Local</c>) register themselves
/// through their own <c>Add*</c> extension method.
/// </summary>
public static class StorageServiceExtensions
{
    /// <summary>
    /// Registers the shared storage services: the layout options and verifier, the provider registry, the usage resolver, the layout guard and an in-memory preference store when none is registered.
    /// </summary>
    public static IServiceCollection AddLariStorage(this IServiceCollection services)
    {
        services.TryAddSingleton(sp => StorageLayoutOptions.FromConfiguration(
            sp.GetRequiredService<IConfiguration>()));
        services.TryAddSingleton(sp => new StorageLayoutVerifier(
            sp.GetServices<IObjectStorage>(),
            sp.GetRequiredService<StorageLayoutOptions>()));
        services.AddSingleton<IStorageProviderRegistry>(sp => new StorageProviderRegistry(
            sp.GetServices<IObjectStorage>(),
            sp.GetRequiredService<StorageLayoutOptions>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, StorageLayoutGuard>());
        services.TryAddSingleton<IStoragePreferenceStore, InMemoryStoragePreferenceStore>();
        services.AddSingleton<IStorageUsageResolver, StorageUsageResolver>();
        // The object storage card of the Storage and health view; the cap is System:Status:ObjectListingMaxObjects.
        services.AddSingleton<IStorageStatisticsSource>(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            var parsed = int.TryParse(configuration["System:Status:ObjectListingMaxObjects"], out var configured) && configured > 0
                ? configured
                : ObjectStorageStatisticsSource.DefaultMaxObjects;
            return new ObjectStorageStatisticsSource(sp.GetRequiredService<IStorageProviderRegistry>(), configuration, parsed);
        });
        return services;
    }
}
