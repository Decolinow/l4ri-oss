using System.Collections.Concurrent;
using Lari.AI.Storage.Domain;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Storage.Configuration;

/// <summary>The three accepted values of <c>Modules:storage:TenantPrefix</c>.</summary>
public enum StorageTenantPrefixMode
{
    /// <summary>On when the store is empty, and what the layout marker says otherwise.</summary>
    Auto,

    /// <summary>Every tenant gets its own folder inside the provider.</summary>
    On,

    /// <summary>No tenant folder (the pre-layout shape of the store).</summary>
    Off,
}

/// <summary>Layout settings of one storage provider.</summary>
public sealed record StorageProviderLayout(string BasePath, bool IgnoreExistingObjects, string ConfigurationKey);

/// <summary>
/// Host-level storage layout settings: <c>Modules:storage:TenantPrefix</c> (all providers) and per provider
/// <c>BasePath</c> and <c>IgnoreExistingObjects</c>. The configuration key of a provider is its name without the
/// <c>storage-</c> prefix (<c>storage-local</c> is <c>local</c>; <c>aws-s3</c>, <c>azure-blob</c> and
/// <c>gcp-gcs</c> are unchanged). <c>BasePath</c> and <c>TenantPrefix</c> also read the
/// <c>STORAGE_{KEY}_BASE_PATH</c> and <c>STORAGE_TENANT_PREFIX</c> environment keys.
/// </summary>
public sealed class StorageLayoutOptions
{
    private readonly IConfiguration _configuration;
    private readonly ConcurrentDictionary<string, StorageProviderLayout> _providers = new(StringComparer.OrdinalIgnoreCase);

    private StorageLayoutOptions(IConfiguration configuration, StorageTenantPrefixMode tenantPrefix)
    {
        _configuration = configuration;
        TenantPrefix = tenantPrefix;
    }

    /// <summary>The configured tenant prefix mode.</summary>
    public StorageTenantPrefixMode TenantPrefix { get; }

    /// <summary>Reads and validates the settings; an invalid value throws and names the setting.</summary>
    public static StorageLayoutOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new StorageLayoutOptions(configuration, ParseTenantPrefix(
            Read(configuration, "Modules:storage:TenantPrefix", "STORAGE_TENANT_PREFIX")));
    }

    /// <summary>The configuration key of a provider: its name without the <c>storage-</c> prefix.</summary>
    public static string ConfigurationKeyFor(string providerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        return providerName.StartsWith("storage-", StringComparison.OrdinalIgnoreCase)
            ? providerName["storage-".Length..]
            : providerName;
    }

    /// <summary>The validated layout of one provider (empty base path when none is configured).</summary>
    public StorageProviderLayout GetProvider(string providerName)
        => _providers.GetOrAdd(providerName, name =>
        {
            var key = ConfigurationKeyFor(name);
            var basePathKey = $"Modules:storage:{key}:BasePath";
            var envKey = "STORAGE_" + key.ToUpperInvariant().Replace('-', '_') + "_BASE_PATH";
            var basePath = StorageLayoutValidator.NormalizeBasePath(Read(_configuration, basePathKey, envKey), basePathKey);
            var ignore = bool.TryParse(_configuration[$"Modules:storage:{key}:IgnoreExistingObjects"], out var parsed) && parsed;
            return new StorageProviderLayout(basePath, ignore, key);
        });

    private static StorageTenantPrefixMode ParseTenantPrefix(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return StorageTenantPrefixMode.Auto;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "true" => StorageTenantPrefixMode.On,
            "false" => StorageTenantPrefixMode.Off,
            _ => throw new ArgumentException(
                $"Invalid storage setting Modules:storage:TenantPrefix: '{value}' is not one of auto, true or false.",
                "Modules:storage:TenantPrefix"),
        };
    }

    private static string? Read(IConfiguration configuration, string key, string environmentKey)
    {
        var value = configuration[key];
        return string.IsNullOrEmpty(value) ? configuration[environmentKey] : value;
    }
}
