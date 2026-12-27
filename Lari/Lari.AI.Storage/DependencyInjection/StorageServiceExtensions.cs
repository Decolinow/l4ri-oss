using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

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
        services.TryAddSingleton<IUserMediaRecordStore, InMemoryUserMediaRecordStore>();
        services.AddSingleton<IStorageUsageResolver, StorageUsageResolver>();
        // The kept original files of knowledge base documents. The resolver is looked up on first use, so a host that lacks
        // one of its dependencies still ingests documents (without keeping the file).
        services.TryAddSingleton<IRagSourceFileStore>(sp => new ObjectStorageRagSourceFileStore(
            () => sp.GetRequiredService<IStorageUsageResolver>()));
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

    /// <summary>
    /// Registers the per-user media store (<see cref="IUserMediaStore"/>), the validated <c>Lari:UserMedia:*</c> options and the
    /// hourly expiry sweeper. An invalid setting throws here, at start-up. The index is the in-memory store of
    /// <see cref="AddLariStorage"/> unless the host registered a durable <see cref="IUserMediaRecordStore"/>; host access tokens
    /// need an <see cref="IUserMediaTokenProtector"/> (the web host registers one in <c>AddLariWeb()</c>).
    /// </summary>
    public static IServiceCollection AddLariUserMedia(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddLariStorage();
        services.TryAddSingleton(UserMediaOptions.FromConfiguration(configuration));
        services.TryAddSingleton<IUserMediaStore>(sp => new ObjectStorageUserMediaStore(
            sp.GetRequiredService<IStorageUsageResolver>(),
            sp.GetRequiredService<IUserMediaRecordStore>(),
            sp.GetRequiredService<UserMediaOptions>(),
            sp.GetService<IUserMediaTokenProtector>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<ObjectStorageUserMediaStore>>()));
        services.TryAddSingleton<Lari.AI.Core.Privacy.IDataSubjectMediaStore>(sp => new UserMediaDataSubjectStore(
            sp.GetRequiredService<IUserMediaStore>(), sp.GetRequiredService<IUserMediaRecordStore>()));
        services.TryAddSingleton<IUserMediaContentReader>(sp => new UserMediaContentReader(sp.GetRequiredService<IUserMediaStore>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, UserMediaExpiryService>(sp => new UserMediaExpiryService(
            sp.GetRequiredService<IUserMediaStore>(),
            sp.GetRequiredService<IUserMediaRecordStore>(),
            sp.GetRequiredService<UserMediaOptions>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<UserMediaExpiryService>>())));
        return services;
    }
}
