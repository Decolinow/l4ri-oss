using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;

namespace Lari.AI.ContractTests.Retrieval;

public sealed class InMemoryGraphExplorerContractTests : GraphExplorerContractTests
{
    protected override Task<(IGraphDocumentStore Store, IGraphExplorer Explorer)?> CreateAsync()
    {
        var store = new InMemoryGraphDocumentStore();
        return Task.FromResult<(IGraphDocumentStore, IGraphExplorer)?>((store, store));
    }
}
