using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Runs;

public sealed class InMemoryRunStoreContractTests : RunStoreContractTests
{
    protected override Task<IRunStore?> CreateStoreAsync()
        => Task.FromResult<IRunStore?>(new InMemoryRunStore());
}
