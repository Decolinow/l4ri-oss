using Lari.AI.Analytics.Parquet.Application;
using Lari.AI.Analytics.Parquet.Configuration;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Storage.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Composition root of the Parquet usage export (<c>Lari.AI.Analytics.Parquet</c>): the module descriptor, the validated options, and
/// the export service and its scheduled trigger. The export runs only when <c>Billing:Export:Enabled</c> is true and a tenant has
/// enabled the module. The service needs an <see cref="IUsageExportStateStore"/> (MongoDB or PostgreSQL) and the storage usage
/// resolver (<c>AddLariStorage</c>); without a state store it is not registered, and the host reports the export as not configured.
/// Call this after the persistence and storage registrations.
/// </summary>
public static class UsageExportServiceExtensions
{
    /// <summary>The module name of the export, as the Modules screen and the tenant enablement know it.</summary>
    public const string ModuleName = "usage-export-parquet";

    /// <summary>The descriptor of the export module (informational parameters only; the settings are the host's).</summary>
    public static ModuleDescriptor Descriptor { get; } = new(
        ModuleName,
        ModuleCategory.Export,
        "Usage export (Parquet)",
        "Exports the usage ledger, the generation rows and the daily rollups as Parquet files to the storage provider chosen for the usage-export storage usage, one folder per UTC day. The host switch is Billing:Export:Enabled.")
    {
        Parameters =
        [
            ReadOnly("Prefix", "File prefix", "The key prefix of every exported file (Billing:Export:Prefix)."),
            ReadOnly("Schedule", "Daily run (UTC)", "The UTC time of day after which the scheduled run exports (Billing:Export:Schedule)."),
            ReadOnly("Compression", "Compression", "snappy or zstd (Billing:Export:Compression)."),
        ],
    };

    private static ModuleParameterDefinition ReadOnly(string name, string display, string description)
        => new(name, display, description, IsRequired: false, IsSecret: false) { IsReadOnly = true };

    /// <summary>Registers the descriptor, the options and (with a state store) the service; throws at startup when a <c>Billing:Export</c> value is not valid.</summary>
    public static IServiceCollection AddLariUsageExport(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(UsageExportOptions.FromConfiguration(configuration));
        services.AddSingleton(Descriptor);

        if (services.All(descriptor => descriptor.ServiceType != typeof(IUsageExportStateStore)))
        {
            return services;
        }

        services.TryAddSingleton<IUsageExportService>(provider => new UsageExportService(
            provider.GetRequiredService<IUsageExportStateStore>(),
            provider.GetRequiredService<IStorageUsageResolver>(),
            provider.GetRequiredService<UsageExportOptions>(),
            provider.GetService<IEmbeddingUsageStore>(),
            provider.GetService<IGenerationUsageStore>(),
            provider.GetService<IUsageRollupStore>(),
            provider.GetService<IModuleEnablementStore>(),
            provider.GetService<IDistributedLockService>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<ILogger<UsageExportService>>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, UsageExportHostedService>(provider => new UsageExportHostedService(
            provider.GetService<ITenantStore>(),
            provider.GetRequiredService<IUsageExportService>(),
            provider.GetRequiredService<IUsageExportStateStore>(),
            provider.GetRequiredService<UsageExportOptions>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<ILogger<UsageExportHostedService>>())));
        return services;
    }
}
