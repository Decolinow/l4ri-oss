using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.VectorStorage.InMemory.Storage;

namespace Lari.AI.ContractTests.Memory;

public sealed class VectorMemoryBackendContractTests : MemoryBackendContractTests
{
    protected override Task<IMemoryBackend?> CreateBackendAsync()
    {
        var store = new InMemoryVectorStore();
        var rag = new DefaultRagService(store, new BagOfWordsEmbeddingGenerator());
        return Task.FromResult<IMemoryBackend?>(
            new VectorMemoryBackend(store, rag, BagOfWordsEmbeddingGenerator.Dimensions));
    }
}
