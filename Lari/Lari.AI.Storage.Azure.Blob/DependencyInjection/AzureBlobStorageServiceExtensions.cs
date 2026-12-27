using Lari.AI.Core.Modules.Domain;
using Lari.AI.Storage.Azure.Blob.Configuration;
using Lari.AI.Storage.Azure.Blob.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Composition root for the Azure Blob storage provider (<c>azure-blob</c>).
/// Registers the module descriptor, binds configuration from
/// <c>Modules:storage:azure-blob:*</c> (env fallback
/// <c>STORAGE_AZURE_BLOB_*</c>), and registers <see cref="IObjectStorage"/>.
/// Consumers resolve the provider through <c>IStorageUsageResolver</c> exactly
/// like <c>storage-local</c>.
/// </summary>
public static class AzureBlobStorageServiceExtensions
{
    /// <summary>Registers the Azure Blob provider, its module descriptor and its options.</summary>
    public static IServiceCollection AddLariStorageAzureBlob(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddLariStorage();

        services.AddSingleton(new ModuleDescriptor(
            AzureBlobObjectStorage.ProviderNameValue,
            ModuleCategory.Storage,
            "Azure Blob Storage")
        {
            Parameters =
            [
                new ModuleParameterDefinition(
                    "Container",
                    "Container",
                    "Blob container that stores all objects. Set by the operator in host configuration (Modules:storage:azure-blob:Container); read-only here, a restart applies changes.",
                    IsRequired: true,
                    IsSecret: false)
                { IsReadOnly = true },
                new ModuleParameterDefinition(
                    "ConnectionString",
                    "Connection String",
                    "Azure Storage connection string (covers Azurite development storage). Set by the operator in host configuration (Modules:storage:azure-blob:ConnectionString); read-only here, a restart applies changes.",
                    IsRequired: true,
                    IsSecret: true)
                { IsReadOnly = true },
                new ModuleParameterDefinition(
                    "BasePath",
                    "Base Path",
                    "Blob name prefix in the container under which Lari stores its objects (one folder per tenant inside it). Empty stores at the container root. Set by the operator in host configuration (Modules:storage:azure-blob:BasePath); read-only here, a restart applies changes.",
                    IsRequired: false,
                    IsSecret: false)
                { IsReadOnly = true },
            ]
        });

        var container = ReadHostConfig(configuration, "Container", "STORAGE_AZURE_BLOB_CONTAINER");
        var connectionString = ReadHostConfig(configuration, "ConnectionString", "STORAGE_AZURE_BLOB_CONNECTION_STRING");

        var options = new AzureBlobStorageOptions
        {
            Container = container ?? string.Empty,
            ConnectionString = connectionString ?? string.Empty,
        };
        if (long.TryParse(ReadHostConfig(configuration, "MaxBufferedReadBytes", "STORAGE_AZURE_BLOB_MAX_BUFFERED_READ_BYTES"), out var maxBytes) && maxBytes > 0)
        {
            options.MaxBufferedReadBytes = maxBytes;
        }

        if (int.TryParse(ReadHostConfig(configuration, "MaxListedKeys", "STORAGE_AZURE_BLOB_MAX_LISTED_KEYS"), out var maxKeys) && maxKeys > 0)
        {
            options.MaxListedKeys = maxKeys;
        }

        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
        services.AddSingleton<IObjectStorage, AzureBlobObjectStorage>();

        return services;
    }

    private static string? ReadHostConfig(
        IConfiguration configuration,
        string parameterName,
        string environmentKey)
    {
        var value = configuration[$"Modules:storage:azure-blob:{parameterName}"];
        if (!string.IsNullOrEmpty(value))
        {
            return value;
        }

        return configuration[environmentKey];
    }
}
