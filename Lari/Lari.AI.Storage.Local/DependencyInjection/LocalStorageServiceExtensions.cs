using Lari.AI.Core.Modules.Domain;
using Lari.AI.Storage.Local.Configuration;
using Lari.AI.Storage.Local.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Composition root for the default in-disk storage provider
/// (<c>storage-local</c>). Registers the module descriptor, binds configuration
/// from <c>Modules:storage:local:RootPath</c> (env fallback
/// <c>STORAGE_LOCAL_ROOT_PATH</c>), and registers <see cref="IObjectStorage"/>.
/// </summary>
public static class LocalStorageServiceExtensions
{
    /// <summary>Registers the local disk provider, its module descriptor and its options.</summary>
    public static IServiceCollection AddLariStorageLocal(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddLariStorage();

        services.AddSingleton(new ModuleDescriptor(
            LocalFileObjectStorage.ProviderNameValue,
            ModuleCategory.Storage,
            "Local Disk")
        {
            Parameters =
            [
                new ModuleParameterDefinition(
                    "RootPath",
                    "Root Path",
                    "Directory under which all objects are stored. Set by the operator in host configuration (Modules:storage:local:RootPath); read-only here, a restart applies changes.",
                    IsRequired: true,
                    IsSecret: false,
                    DefaultValue: "data/storage")
                { IsReadOnly = true },
                new ModuleParameterDefinition(
                    "BasePath",
                    "Base Path",
                    "Sub-folder of the root path under which Lari stores its objects (one folder per tenant inside it). Empty stores directly in the root. Set by the operator in host configuration (Modules:storage:local:BasePath); read-only here, a restart applies changes.",
                    IsRequired: false,
                    IsSecret: false)
                { IsReadOnly = true }
            ]
        });

        var rootPath = ReadHostConfig(configuration, "RootPath", "STORAGE_LOCAL_ROOT_PATH") ?? "data/storage";
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new LocalStorageOptions { RootPath = rootPath }));
        services.AddSingleton<IObjectStorage, LocalFileObjectStorage>();

        return services;
    }

    private static string? ReadHostConfig(
        IConfiguration configuration,
        string parameterName,
        string environmentKey)
    {
        var value = configuration[$"Modules:storage:local:{parameterName}"];
        if (!string.IsNullOrEmpty(value))
        {
            return value;
        }

        return configuration[environmentKey];
    }
}
