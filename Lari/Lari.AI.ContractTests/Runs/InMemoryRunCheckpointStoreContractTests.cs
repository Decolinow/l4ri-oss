using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;


namespace Lari.AI.ContractTests.Runs;

public sealed class InMemoryRunCheckpointStoreContractTests : RunCheckpointStoreContractTests
{
    protected override Task<IRunCheckpointStore?> CreateStoreAsync()
        => Task.FromResult<IRunCheckpointStore?>(new InMemoryRunCheckpointStore());
}
