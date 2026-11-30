namespace Lari.AI.Storage.Ports;

/// <summary>
/// Process-wide catalog mapping provider name → <see cref="IObjectStorage"/>
/// instance for every storage provider wired into the current host. Populated
/// at startup from the provider packages' own <c>Add*</c> extension methods
/// (each registers its <c>IObjectStorage</c> singleton), not tenant-scoped.
/// </summary>
public interface IStorageProviderRegistry
{
    /// <summary>
    /// Returns the provider registered under <paramref name="providerName"/>
    /// (case-insensitive), or <c>null</c> when no such provider is wired in.
    /// </summary>
    IObjectStorage? TryGet(string providerName);

    /// <summary>Every provider wired into the host (deduplicated by name).</summary>
    IReadOnlyCollection<IObjectStorage> All { get; }
}
