using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Bundles an already-registered <see cref="IGraphDocumentStore"/> and
/// <see cref="IGraphRetrievalBackend"/> into an <see cref="IGraphStoreHandle"/>
/// — the "safe to inject everywhere" default used when no GraphStorage module
/// is bound for the tenant, mirroring how <c>TenantAwareVectorStoreResolver</c>
/// falls back to the startup <see cref="IVectorStore"/> singleton.
/// </summary>
public sealed class DefaultGraphStoreHandle : IGraphStoreHandle
{
    /// <summary>Creates the handle over the document store and the retrieval backend.</summary>
    public DefaultGraphStoreHandle(
        IGraphDocumentStore documentStore,
        IGraphRetrievalBackend retrievalBackend)
    {
        DocumentStore = documentStore;
        RetrievalBackend = retrievalBackend;
    }

    /// <inheritdoc />
    public IGraphDocumentStore DocumentStore { get; }

    /// <inheritdoc />
    public IGraphRetrievalBackend RetrievalBackend { get; }
}
