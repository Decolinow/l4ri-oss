using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Runs;

/// <summary>The process-local allocator: two instances over one ledger stand for two publishers of one process.</summary>
public sealed class InMemoryRunEventSequenceAllocatorContractTests : RunEventSequenceAllocatorContractTests
{
    protected override Task<(IRunEventSequenceAllocator First, IRunEventSequenceAllocator Second)?> CreateAllocatorsAsync()
    {
        var ledger = new RunSequenceLedger();
        return Task.FromResult<(IRunEventSequenceAllocator, IRunEventSequenceAllocator)?>(
            (new LocalRunEventSequenceAllocator(ledger), new LocalRunEventSequenceAllocator(ledger)));
    }
}
