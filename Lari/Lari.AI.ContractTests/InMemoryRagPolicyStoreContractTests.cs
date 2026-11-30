using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryRagPolicyStoreContractTests : RagPolicyStoreContractTests
{
    protected override Task<IRagPolicyStore?> CreateStoreAsync()
        => Task.FromResult<IRagPolicyStore?>(new InMemoryRagPolicyStore());
}
