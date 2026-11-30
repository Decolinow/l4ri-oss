using Lari.AI.Core.Memory.Graph;
using Lari.AI.Runtime.Memory.Graph;

namespace Lari.AI.ContractTests;

public sealed class InMemoryMemoryGraphStoreContractTests : MemoryGraphStoreContractTests
{
    protected override Task<(IMemoryGraphStore Store, IMemoryGraphRecordSource Records)?> CreateAsync()
    {
        var store = new InMemoryMemoryGraphStore();
        return Task.FromResult<(IMemoryGraphStore, IMemoryGraphRecordSource)?>((store, store));
    }
}
