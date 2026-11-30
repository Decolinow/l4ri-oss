namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Resolves the GraphStorage module that should answer for a tenant and a
/// capability ("retrieval"/"memory"), mirroring
/// <see cref="IActiveVectorStoreProvider"/>.
/// </summary>
public interface IActiveGraphStoreProvider
{
    /// <summary>
    /// Returns the name of the graph store the tenant uses for the capability, or <c>null</c> when none is configured.
    /// </summary>
    ValueTask<string?> GetActiveGraphStoreAsync(
        string tenantId, string capability, CancellationToken cancellationToken = default);
}
