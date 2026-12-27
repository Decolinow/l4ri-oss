using Lari.AI.Core.Modules.Domain;
using Lari.AI.Storage.Google.Gcs.Configuration;
using Lari.AI.Storage.Google.Gcs.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Composition root for the Google Cloud Storage provider (<c>gcp-gcs</c>).
/// Registers the module descriptor, binds configuration from
/// <c>Modules:storage:gcp-gcs:*</c> (env fallback <c>STORAGE_GCP_GCS_*</c>),
/// and registers <see cref="IObjectStorage"/>. Consumers resolve the provider
/// through <c>IStorageUsageResolver</c> exactly like <c>storage-local</c>.
/// </summary>
public static class GcsStorageServiceExtensions
{
    /// <summary>Registers the Google Cloud Storage provider, its module descriptor and its options.</summary>
    public static IServiceCollection AddLariStorageGcpGcs(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddLariStorage();

        services.AddSingleton(new ModuleDescriptor(
            GcsObjectStorage.ProviderNameValue,
            ModuleCategory.Storage,
            "Google Cloud Storage")
        {
            Parameters =
            [
                new ModuleParameterDefinition(
                    "Bucket",
                    "Bucket",
                    "GCS bucket that stores all objects. Set by the operator in host configuration (Modules:storage:gcp-gcs:Bucket); read-only here, a restart applies changes.",
                    IsRequired: true,
                    IsSecret: false)
                { IsReadOnly = true },
                new ModuleParameterDefinition(
                    "ProjectId",
                    "Project Id",
                    "GCP project id (informational for bucket-scoped operations). Set by the operator in host configuration (Modules:storage:gcp-gcs:ProjectId); read-only here, a restart applies changes.",
                    IsRequired: false,
                    IsSecret: false)
                { IsReadOnly = true },
                new ModuleParameterDefinition(
                    "JsonCredentialsPath",
                    "Credentials JSON Path",
                    "Path to a service-account JSON credential file; omit for Application Default Credentials. Set by the operator in host configuration (Modules:storage:gcp-gcs:JsonCredentialsPath); read-only here, a restart applies changes.",
                    IsRequired: false,
                    IsSecret: true)
                { IsReadOnly = true },
                new ModuleParameterDefinition(
                    "BasePath",
                    "Base Path",
                    "Object name prefix in the bucket under which Lari stores its objects (one folder per tenant inside it). Empty stores at the bucket root. Set by the operator in host configuration (Modules:storage:gcp-gcs:BasePath); read-only here, a restart applies changes.",
                    IsRequired: false,
                    IsSecret: false)
                { IsReadOnly = true },
            ]
        });

        var bucket = ReadHostConfig(configuration, "Bucket", "STORAGE_GCP_GCS_BUCKET");
        var projectId = ReadHostConfig(configuration, "ProjectId", "STORAGE_GCP_GCS_PROJECT_ID");
        var jsonCredentialsPath = ReadHostConfig(configuration, "JsonCredentialsPath", "STORAGE_GCP_GCS_JSON_CREDENTIALS_PATH");

        var options = new GcsStorageOptions
        {
            Bucket = bucket ?? string.Empty,
            ProjectId = projectId,
            JsonCredentialsPath = jsonCredentialsPath,
        };
        if (long.TryParse(ReadHostConfig(configuration, "MaxBufferedReadBytes", "STORAGE_GCP_GCS_MAX_BUFFERED_READ_BYTES"), out var maxBytes) && maxBytes > 0)
        {
            options.MaxBufferedReadBytes = maxBytes;
        }

        if (int.TryParse(ReadHostConfig(configuration, "MaxListedKeys", "STORAGE_GCP_GCS_MAX_LISTED_KEYS"), out var maxKeys) && maxKeys > 0)
        {
            options.MaxListedKeys = maxKeys;
        }

        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
        services.AddSingleton<IObjectStorage, GcsObjectStorage>();

        return services;
    }

    private static string? ReadHostConfig(
        IConfiguration configuration,
        string parameterName,
        string environmentKey)
    {
        var value = configuration[$"Modules:storage:gcp-gcs:{parameterName}"];
        if (!string.IsNullOrEmpty(value))
        {
            return value;
        }

        return configuration[environmentKey];
    }
}
