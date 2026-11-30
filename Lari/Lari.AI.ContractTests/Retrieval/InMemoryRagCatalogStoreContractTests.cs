using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Retrieval;

public sealed class InMemoryRagCatalogStoreContractTests : RagCatalogStoreContractTests
{
    protected override Task<IRagCatalogStore?> CreateStoreAsync()
        => Task.FromResult<IRagCatalogStore?>(new InMemoryRagCatalogStore());
}
