namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Factory that builds an <see cref="IVectorStore"/> for a specific
/// VectorStorage module using per-tenant configuration values. Mirrors
/// <see cref="Lari.AI.Core.Providers.Ports.IChatClientFactory"/> for model providers.
/// </summary>
public interface IVectorStoreFactory
{
    /// <summary>Module name this factory supports (e.g. "qdrant").</summary>
    string ModuleName { get; }

    /// <summary>
    /// Creates a vector store client for the given module using the supplied
    /// configuration key/value pairs.
    /// </summary>
    IVectorStore CreateStore(string moduleName, IReadOnlyDictionary<string, string> config);
}
