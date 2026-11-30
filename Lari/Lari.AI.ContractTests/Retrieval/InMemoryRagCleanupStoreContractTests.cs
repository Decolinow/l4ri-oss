using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Retrieval;

public sealed class InMemoryRagCleanupStoreContractTests : RagCleanupStoreContractTests
{
    protected override Task<IRagCleanupStore?> CreateStoreAsync()
        => Task.FromResult<IRagCleanupStore?>(new InMemoryRagCleanupStore());
}
