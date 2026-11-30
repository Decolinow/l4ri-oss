using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryMemoryPolicyStoreContractTests : MemoryPolicyStoreContractTests
{
    protected override Task<IMemoryPolicyStore?> CreateStoreAsync()
        => Task.FromResult<IMemoryPolicyStore?>(new InMemoryMemoryPolicyStore());
}
