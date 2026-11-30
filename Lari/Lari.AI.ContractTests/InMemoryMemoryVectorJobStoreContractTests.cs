using Lari.AI.Core.Memory.Vector;
using Lari.AI.Runtime.Memory.Vector;

namespace Lari.AI.ContractTests;

public sealed class InMemoryMemoryVectorJobStoreContractTests : MemoryVectorJobStoreContractTests
{
    protected override Task<IMemoryVectorJobStore?> CreateStoreAsync()
        => Task.FromResult<IMemoryVectorJobStore?>(new InMemoryMemoryVectorJobStore());
}
