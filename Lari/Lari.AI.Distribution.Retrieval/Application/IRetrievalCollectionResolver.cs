using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Distribution.Retrieval.Application;

/// <summary>
/// Worker-side ownership check: finds the collection of a tenant behind a vector store collection name. A worker's vector index
/// is shared by tenants, so <see cref="RetrievalInvocationHandler"/> refuses a name this returns no collection for.
/// </summary>
public interface IRetrievalCollectionResolver
{
    /// <summary>Returns the collection of <paramref name="tenantId"/> whose vector store name is exactly <paramref name="vectorStoreName"/>, or null.</summary>
    ValueTask<RagCollectionRecord?> ResolveAsync(string tenantId, string vectorStoreName, CancellationToken cancellationToken = default);
}
