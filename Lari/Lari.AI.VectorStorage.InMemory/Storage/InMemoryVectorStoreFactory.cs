using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.VectorStorage.InMemory.Storage;

/// <summary>
/// Resolves the single DI-registered <see cref="InMemoryVectorStore"/>
/// singleton for every tenant/config combination — tenant isolation comes
/// from RAG/memory code namespacing collection names per tenant (see
/// <c>DefaultRagManagementService.BuildVectorStoreName</c>), the same way
/// Qdrant's factory shares one Qdrant server across tenants. A DI singleton
/// rather than a hand-rolled
/// static field so it participates in the normal service lifetime/testing
/// story instead of leaking process-wide state outside DI's control.
/// </summary>
internal sealed class InMemoryVectorStoreFactory : IVectorStoreFactory
{
    private readonly InMemoryVectorStore _store;

    public string ModuleName => "in-memory-vector";

    public InMemoryVectorStoreFactory(InMemoryVectorStore store)
    {
        _store = store;
    }

    public IVectorStore CreateStore(string moduleName, IReadOnlyDictionary<string, string> config)
        => _store;
}
