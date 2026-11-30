namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Resolves the active <c>VectorStorage</c> module name for a
/// (tenant, capability) pair — the capability dimension is what lets RAG
/// and Memory point at different vector clusters independently.
/// </summary>
public interface IActiveVectorStoreProvider
{
    /// <summary>
    /// Returns the name of the vector store the tenant uses for the capability, or <c>null</c> when none is configured.
    /// </summary>
    ValueTask<string?> GetActiveVectorStoreAsync(
        string tenantId,
        string capability,
        CancellationToken cancellationToken = default);
}
