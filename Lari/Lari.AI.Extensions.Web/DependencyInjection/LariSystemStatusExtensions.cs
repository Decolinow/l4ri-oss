using Lari.AI.Core.Status.Ports;
using Lari.AI.Extensions.Web.Status;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registration of the system status feature (<c>GET api/admin/system/status</c> and the storage figures) in the service collection.</summary>
public static class LariSystemStatusExtensions
{
    /// <summary>
    /// Registers the system status: the service with its two caches, the probe tracker and the publisher that runs the health checks
    /// tagged <c>status</c> in the background every <c>System:Status:ProbePeriodSeconds</c>. It needs the configuration, which
    /// <c>AddLariWebApi()</c> does not receive, so the host calls it right after.
    /// </summary>
    public static IServiceCollection AddLariSystemStatus(this IServiceCollection services, IConfiguration configuration)
    {
        var options = StatusOptions.Read(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(options);
        services.TryAddSingleton<StatusProbeTracker>();
        services.TryAddSingleton<SystemStatusService>();
        services.TryAddSingleton<StorageStatusService>();
        // The datastore gauges read the cached figures of the Storage view; created at host start so the instruments exist before the first scrape.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, StoreStatisticsMetrics>());
        services.TryAddScoped<SystemStatusBuilder>();
        services.TryAddSingleton<IBackupStatusSource, DirectoryBackupStatusSource>();
        // Scoped: the stores a contributor reads are scoped in some hosts, and the service collects inside its own scope.
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISystemStatusContributor, ApprovalsStatusContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISystemStatusContributor, ScheduledTriggersStatusContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISystemStatusContributor, RetentionStatusContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISystemStatusContributor, LimitsStatusContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISystemStatusContributor, ExtractionStatusContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISystemStatusContributor, BackupStatusContributor>());
        // The local disk card of the Storage and health view (the other sources register with the store they measure).
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStorageStatisticsSource, DiskStorageStatisticsSource>());
        services.AddSingleton<IHealthCheckPublisher, StatusHealthPublisher>();
        services.Configure<HealthCheckPublisherOptions>(publisher =>
        {
            publisher.Delay = TimeSpan.FromSeconds(5);
            publisher.Period = TimeSpan.FromSeconds(options.ProbePeriodSeconds);
            publisher.Predicate = check => check.Tags.Contains(StatusProbeTracker.Tag);
        });
        return services;
    }
}
