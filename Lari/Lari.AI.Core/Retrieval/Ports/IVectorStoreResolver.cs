using Lari.AI.Core.Modules.Ports;
namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Resolves the <see cref="IVectorStore"/> a tenant's traffic should
/// actually hit, based on the tenant's active VectorStorage module
/// (<see cref="IActiveVectorStoreProvider"/>) and any per-tenant connection
/// parameters stored in <see cref="IModuleConfigStore"/>. The
/// capability argument of <see cref="ResolveAsync"/> distinguishes callers (e.g.
/// <c>"retrieval"</c> vs <c>"memory"</c>) so a tenant can bind each
/// capability to a different vector cluster.
/// </summary>
public interface IVectorStoreResolver
{
    /// <summary>Returns the vector store for <paramref name="tenantId"/> and the named capability (<c>"retrieval"</c> or <c>"memory"</c>).</summary>
    ValueTask<IVectorStore> ResolveAsync(
        string tenantId,
        string capability,
        CancellationToken cancellationToken = default);
}
