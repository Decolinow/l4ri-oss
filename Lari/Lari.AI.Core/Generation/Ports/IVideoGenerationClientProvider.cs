namespace Lari.AI.Core.Generation.Ports;

/// <summary>Resolves a tenant-scoped, first-party video provider.</summary>
public interface IVideoGenerationClientProvider
{
    /// <summary>
    /// Returns the client with the given name (or the default one when <paramref name="name"/> is <c>null</c>) for the tenant, or <c>null</c> when none is configured.
    /// </summary>
    ValueTask<IVideoGenerationClient?> GetClientAsync(
        string? name,
        string? tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the names of the registered clients.</summary>
    IReadOnlyList<string> GetRegisteredClientNames();
}
