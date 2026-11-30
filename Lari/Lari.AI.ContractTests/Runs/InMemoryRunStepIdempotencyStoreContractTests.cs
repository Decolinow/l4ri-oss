using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;


namespace Lari.AI.ContractTests.Runs;

public sealed class InMemoryRunStepIdempotencyStoreContractTests : RunStepIdempotencyStoreContractTests
{
    protected override Task<IRunStepIdempotencyStore?> CreateStoreAsync()
        => Task.FromResult<IRunStepIdempotencyStore?>(new InMemoryRunStepIdempotencyStore(TestBeginLease));
}
