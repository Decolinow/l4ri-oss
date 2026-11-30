namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Factory that builds an <see cref="IGraphStoreHandle"/> for a specific
/// GraphStorage module using per-tenant configuration values. The graph
/// counterpart of <see cref="IVectorStoreFactory"/>, so
/// multiple independently-scaled graph clusters can be registered and a
/// tenant's capability resolved against the right one.
/// </summary>
public interface IGraphStoreFactory
{
    /// <summary>Module name this factory supports (e.g. "neo4j").</summary>
    string ModuleName { get; }

    /// <summary>
    /// Creates a graph store handle for the given module using the supplied
    /// configuration key/value pairs.
    /// </summary>
    IGraphStoreHandle CreateStore(string moduleName, IReadOnlyDictionary<string, string> config);
}
