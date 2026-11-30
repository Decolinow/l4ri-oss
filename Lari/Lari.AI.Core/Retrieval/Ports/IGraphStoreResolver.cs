namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Resolves the <see cref="IGraphStoreHandle"/> backing a tenant's currently
/// active GraphStorage module for a capability, mirroring
/// <see cref="IVectorStoreResolver"/>.
/// </summary>
public interface IGraphStoreResolver
{
    /// <summary>Resolves the graph store of the tenant for the capability.</summary>
    ValueTask<IGraphStoreHandle> ResolveAsync(
        string tenantId, string capability, CancellationToken cancellationToken = default);
}
