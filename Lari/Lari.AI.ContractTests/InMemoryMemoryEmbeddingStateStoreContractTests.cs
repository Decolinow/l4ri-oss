using Lari.AI.Core.Memory.Vector;
using Lari.AI.Runtime.Memory.Vector;

namespace Lari.AI.ContractTests;

public sealed class InMemoryMemoryEmbeddingStateStoreContractTests : MemoryEmbeddingStateStoreContractTests
{
    protected override Task<IMemoryEmbeddingStateStore?> CreateStoreAsync()
        => Task.FromResult<IMemoryEmbeddingStateStore?>(new InMemoryMemoryEmbeddingStateStore());
}
