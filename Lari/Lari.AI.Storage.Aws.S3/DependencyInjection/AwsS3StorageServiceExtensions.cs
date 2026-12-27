using Lari.AI.Core.Modules.Domain;
using Lari.AI.Storage.Aws.S3.Configuration;
using Lari.AI.Storage.Aws.S3.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Composition root for the Amazon S3 storage provider (<c>aws-s3</c>).
/// Registers the module descriptor, binds configuration from
/// <c>Modules:storage:aws-s3:*</c> (env fallback <c>STORAGE_AWS_S3_*</c>),
/// and registers <see cref="IObjectStorage"/>. Consumers resolve the provider
/// through <c>IStorageUsageResolver</c> exactly like <c>storage-local</c>.
/// </summary>
public static class AwsS3StorageServiceExtensions
{
    /// <summary>Registers the Amazon S3 provider, its module descriptor and its options.</summary>
    public static IServiceCollection AddLariStorageAwsS3(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddLariStorage();

        services.AddSingleton(new ModuleDescriptor(
            S3ObjectStorage.ProviderNameValue,
            ModuleCategory.Storage,
            "Amazon S3")
        {
            Parameters =
            [
                new ModuleParameterDefinition(
                    "Bucket",
                    "Bucket",
                    "S3 bucket that stores all objects. Set by the operator in host configuration (Modules:storage:aws-s3:Bucket); read-only here, a restart applies changes.",
                    IsRequired: true,
                    IsSecret: false)
                { IsReadOnly = true },
                new ModuleParameterDefinition(
                    "Region",
                    "Region",
                    "AWS region; ignored when ServiceUrl is set. Set by the operator in host configuration (Modules:storage:aws-s3:Region); read-only here, a restart applies changes.",
                    IsRequired: false,
                    IsSecret: false)
                { Type = ModuleParameterType.Enum, AllowedValues = [new("us-east-1"), new("eu-west-1"), new("us-west-2")], AllowCustomValue = true, ValidationPattern = @"^[a-z]{2}(-[a-z]+)+-\d{1,2}$", FormatHint = "AWS region id, for example us-east-1", IsReadOnly = true },
                new ModuleParameterDefinition(
                    "AccessKeyId",
                    "Access Key Id",
                    "AWS access key id; omit both keys to use the default credential chain. Set by the operator in host configuration (Modules:storage:aws-s3:AccessKeyId); read-only here, a restart applies changes.",
                    IsRequired: false,
                    IsSecret: true)
                { IsReadOnly = true },
                new ModuleParameterDefinition(
                    "SecretAccessKey",
                    "Secret Access Key",
                    "AWS secret access key; omit both keys to use the default credential chain. Set by the operator in host configuration (Modules:storage:aws-s3:SecretAccessKey); read-only here, a restart applies changes.",
                    IsRequired: false,
                    IsSecret: true)
                { IsReadOnly = true },
                new ModuleParameterDefinition(
                    "ServiceUrl",
                    "Service URL",
                    "Custom endpoint, e.g. an S3-compatible emulator (MinIO). Set by the operator in host configuration (Modules:storage:aws-s3:ServiceUrl); read-only here, a restart applies changes.",
                    IsRequired: false,
                    IsSecret: false)
                { Type = ModuleParameterType.Url, IsReadOnly = true },
                new ModuleParameterDefinition(
                    "ForcePathStyle",
                    "Force Path Style",
                    "Use path-style instead of virtual-hosted addressing (required for emulators). Set by the operator in host configuration (Modules:storage:aws-s3:ForcePathStyle); read-only here, a restart applies changes.",
                    IsRequired: false,
                    IsSecret: false,
                    DefaultValue: "false")
                { Type = ModuleParameterType.Bool, IsReadOnly = true },
                new ModuleParameterDefinition(
                    "BasePath",
                    "Base Path",
                    "Key prefix in the bucket under which Lari stores its objects (one folder per tenant inside it). Empty stores at the bucket root. Set by the operator in host configuration (Modules:storage:aws-s3:BasePath); read-only here, a restart applies changes.",
                    IsRequired: false,
                    IsSecret: false)
                { IsReadOnly = true },
            ]
        });

        var bucket = ReadHostConfig(configuration, "Bucket", "STORAGE_AWS_S3_BUCKET");
        var region = ReadHostConfig(configuration, "Region", "STORAGE_AWS_S3_REGION");
        var accessKeyId = ReadHostConfig(configuration, "AccessKeyId", "STORAGE_AWS_S3_ACCESS_KEY_ID");
        var secretAccessKey = ReadHostConfig(configuration, "SecretAccessKey", "STORAGE_AWS_S3_SECRET_ACCESS_KEY");
        var serviceUrl = ReadHostConfig(configuration, "ServiceUrl", "STORAGE_AWS_S3_SERVICE_URL");
        var forcePathStyle = bool.TryParse(
            ReadHostConfig(configuration, "ForcePathStyle", "STORAGE_AWS_S3_FORCE_PATH_STYLE"),
            out var parsedForcePathStyle) && parsedForcePathStyle;

        var options = new AwsS3StorageOptions
        {
            Bucket = bucket ?? string.Empty,
            Region = region,
            AccessKeyId = accessKeyId,
            SecretAccessKey = secretAccessKey,
            ServiceUrl = serviceUrl,
            ForcePathStyle = forcePathStyle,
        };
        if (long.TryParse(ReadHostConfig(configuration, "MaxBufferedReadBytes", "STORAGE_AWS_S3_MAX_BUFFERED_READ_BYTES"), out var maxBytes) && maxBytes > 0)
        {
            options.MaxBufferedReadBytes = maxBytes;
        }

        if (int.TryParse(ReadHostConfig(configuration, "MaxListedKeys", "STORAGE_AWS_S3_MAX_LISTED_KEYS"), out var maxKeys) && maxKeys > 0)
        {
            options.MaxListedKeys = maxKeys;
        }

        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
        services.AddSingleton<IObjectStorage, S3ObjectStorage>();

        return services;
    }

    private static string? ReadHostConfig(
        IConfiguration configuration,
        string parameterName,
        string environmentKey)
    {
        var value = configuration[$"Modules:storage:aws-s3:{parameterName}"];
        if (!string.IsNullOrEmpty(value))
        {
            return value;
        }

        return configuration[environmentKey];
    }
}
