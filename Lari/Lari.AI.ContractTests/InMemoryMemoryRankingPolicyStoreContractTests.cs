using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryMemoryRankingPolicyStoreContractTests : MemoryRankingPolicyStoreContractTests
{
    protected override Task<IMemoryRankingPolicyStore?> CreateStoreAsync()
        => Task.FromResult<IMemoryRankingPolicyStore?>(new InMemoryMemoryRankingPolicyStore());
}
