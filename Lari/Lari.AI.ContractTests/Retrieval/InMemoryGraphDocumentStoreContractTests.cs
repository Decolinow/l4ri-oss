using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;

namespace Lari.AI.ContractTests.Retrieval;

public sealed class InMemoryGraphDocumentStoreContractTests : GraphDocumentStoreContractTests
{
    protected override Task<IGraphDocumentStore?> CreateStoreAsync()
        => Task.FromResult<IGraphDocumentStore?>(new InMemoryGraphDocumentStore());
}
