using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>
/// Resolves a tenant-scoped, first-party image provider. A null result means
/// the host has no typed provider configured and the bounded context may use
/// its integration-catalog fallback.
/// </summary>
public interface IImageGenerationClientProvider
{
    /// <summary>
    /// Returns the client with the given name (or the default one when <paramref name="name"/> is <c>null</c>) for the tenant, or <c>null</c> when none is configured.
    /// </summary>
    ValueTask<IImageGenerationClient?> GetClientAsync(
        string? name,
        string? tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the names of the registered clients.</summary>
    IReadOnlyList<string> GetRegisteredClientNames();
}
