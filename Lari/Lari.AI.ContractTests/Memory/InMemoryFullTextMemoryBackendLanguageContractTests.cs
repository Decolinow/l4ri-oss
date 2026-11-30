using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Application;

namespace Lari.AI.ContractTests.Memory;

public sealed class InMemoryFullTextPortugueseContractTests : PortugueseMemoryBackendContractTests
{
    protected override Task<IMemoryBackend?> CreateBackendAsync(MemoryFullTextOptions options)
        => Task.FromResult<IMemoryBackend?>(new InMemoryFullTextMemoryBackend(options));
}

public sealed class InMemoryFullTextEnglishContractTests : EnglishMemoryBackendContractTests
{
    protected override Task<IMemoryBackend?> CreateBackendAsync(MemoryFullTextOptions options)
        => Task.FromResult<IMemoryBackend?>(new InMemoryFullTextMemoryBackend(options));
}
