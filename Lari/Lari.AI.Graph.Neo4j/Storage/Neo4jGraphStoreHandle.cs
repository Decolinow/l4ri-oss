using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Retrieval.Ports;
using Neo4j.Driver;

namespace Lari.AI.Graph.Neo4j;

/// <summary>
/// Bundles one Neo4j cluster's document graph and entity retrieval backend.
/// Owns the <see cref="IDriver"/> the factory created for this handle.
/// </summary>
public sealed class Neo4jGraphStoreHandle : IGraphStoreHandle, IAsyncDisposable
{
    /// <summary>Creates a handle over the given parts.</summary>
    /// <param name="documentStore">Store that writes documents to the graph.</param>
    /// <param name="retrievalBackend">Backend that searches the graph.</param>
    /// <param name="driver">Driver of the cluster, owned by the handle: <see cref="DisposeAsync"/> disposes it.</param>
    /// <param name="memoryGraph">Memory graph built over the same driver, or <see langword="null"/> when the cluster has none.</param>
    public Neo4jGraphStoreHandle(
        IGraphDocumentStore documentStore,
        IGraphRetrievalBackend retrievalBackend,
        IDriver driver,
        MemoryGraphBackend? memoryGraph = null)
    {
        MemoryGraph = memoryGraph;
        DocumentStore = documentStore;
        RetrievalBackend = retrievalBackend;
        _driver = driver;
    }

    /// <inheritdoc/>
    public IGraphDocumentStore DocumentStore { get; }

    /// <inheritdoc/>
    public IGraphRetrievalBackend RetrievalBackend { get; }

    /// <summary>The memory graph of this cluster, built over the same driver.</summary>
    public MemoryGraphBackend? MemoryGraph { get; }

    /// <summary>The driver of this cluster, so the memory tier uses the cluster of the tenant and not the host default.</summary>
    public IDriver Driver => _driver;

    private readonly IDriver _driver;

    /// <summary>Disposes the driver of the cluster, which closes its connection pool. The handle is <see cref="IAsyncDisposable"/>, so a container that created it (a singleton registered with a factory) or an <c>await using</c> disposes it.</summary>
    public async ValueTask DisposeAsync()
    {
        await _driver.DisposeAsync();
    }
}
