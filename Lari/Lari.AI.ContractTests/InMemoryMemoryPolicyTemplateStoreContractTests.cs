using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryMemoryPolicyTemplateStoreContractTests : MemoryPolicyTemplateStoreContractTests
{
    protected override Task<IMemoryPolicyTemplateStore?> CreateStoreAsync()
        => Task.FromResult<IMemoryPolicyTemplateStore?>(new InMemoryMemoryPolicyTemplateStore());
}
