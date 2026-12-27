namespace Lari.AI.Core.Generation.Ports;

/// <summary>Resolves a tenant-scoped speech-to-text provider.</summary>
public interface ITranscriptionClientProvider
{
    /// <summary>
    /// Returns the client with the given name for the tenant, or <c>null</c> when none is configured.
    /// </summary>
    ValueTask<ITranscriptionClient?> GetClientAsync(
        string? name,
        string? tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the names of the registered clients.</summary>
    IReadOnlyList<string> GetRegisteredClientNames();
}
