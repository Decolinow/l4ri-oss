using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Runs;

public sealed class InMemoryRunEventBusFencingContractTests : RunEventBusFencingContractTests
{
    protected override Task<IRunEventBus?> CreateBusAsync()
        => Task.FromResult<IRunEventBus?>(new InMemoryRunEventBus());
}
