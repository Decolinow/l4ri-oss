namespace Lari.AI.Storage.Domain;

/// <summary>
/// Thrown when a storage usage resolves to a provider that is not wired into
/// the current host — either the configured provider name is unknown to
/// <c>IStorageProviderRegistry</c> or the name does not map to a registered
/// <c>ModuleCategory.Storage</c> descriptor. The caller should translate this
/// into an appropriate HTTP response (500/503) at the API boundary; there is
/// never a silent fallback to another provider.
/// </summary>
public sealed class StorageProviderNotConfiguredException : Exception
{
    /// <summary>Name of the provider.</summary>
    public string ProviderName { get; }

    /// <summary>Creates the exception for the provider.</summary>
    public StorageProviderNotConfiguredException(string providerName)
        : base($"Storage provider '{providerName}' is not wired into this host.")
    {
        ProviderName = providerName;
    }

    /// <summary>Creates the exception for the provider with a message.</summary>
    public StorageProviderNotConfiguredException(string providerName, string message)
        : base(message)
    {
        ProviderName = providerName;
    }

    /// <summary>Creates the exception for the provider with a message and the exception that caused it.</summary>
    public StorageProviderNotConfiguredException(string providerName, string message, Exception inner)
        : base(message, inner)
    {
        ProviderName = providerName;
    }
}
