using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.VectorStorage.InMemory.Storage;

namespace Lari.AI.ContractTests.Retrieval;

public sealed class InMemoryVectorStoreContractTests : VectorStoreContractTests
{
    protected override Task<IVectorStore?> CreateStoreAsync()
        => Task.FromResult<IVectorStore?>(new InMemoryVectorStore());
}
