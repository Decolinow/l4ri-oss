using Lari.AI.Core.Memory.Graph;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Bundles the graph-backed ports a resolved cluster answers — mirrors how a
/// vector store bundles search behind one <see cref="IVectorStore"/>.
/// </summary>
public interface IGraphStoreHandle
{
    /// <summary>The store that writes documents to the graph.</summary>
    IGraphDocumentStore DocumentStore { get; }

    /// <summary>The backend that searches the graph.</summary>
    IGraphRetrievalBackend RetrievalBackend { get; }

    /// <summary>
    /// The memory graph of this cluster (the entities and relations derived from the user's memories), or <see langword="null"/>
    /// when the storage module does not hold one; the memory map then still works, from the audit store.
    /// </summary>
    MemoryGraphBackend? MemoryGraph => null;
}
