using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryMemoryAuditStoreContractTests : MemoryAuditStoreContractTests
{
    protected override Task<IMemoryAuditStore?> CreateStoreAsync()
        => Task.FromResult<IMemoryAuditStore?>(new InMemoryMemoryAuditStore());
}
