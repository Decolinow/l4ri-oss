using Lari.AI.Core.Memory.Graph;
using Lari.AI.Runtime.Memory.Graph;

namespace Lari.AI.ContractTests;

public sealed class InMemoryMemoryGraphJobStoreContractTests : MemoryGraphJobStoreContractTests
{
    protected override Task<IMemoryGraphJobStore?> CreateStoreAsync()
        => Task.FromResult<IMemoryGraphJobStore?>(new InMemoryMemoryGraphJobStore());
}
