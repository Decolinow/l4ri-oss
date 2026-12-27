using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Application;

namespace Lari.AI.ContractTests.Memory;

public sealed class InMemoryFullTextMemoryBackendContractTests : MemoryBackendContractTests
{
    protected override bool SupportsContentLookup => true;

    protected override Task<IMemoryBackend?> CreateBackendAsync()
        => Task.FromResult<IMemoryBackend?>(new InMemoryFullTextMemoryBackend());
}
