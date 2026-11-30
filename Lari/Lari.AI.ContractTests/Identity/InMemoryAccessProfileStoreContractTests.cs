using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Identity;

public sealed class InMemoryAccessProfileStoreContractTests : AccessProfileStoreContractTests
{
    protected override Task<IAccessProfileStore?> CreateStoreAsync()
        => Task.FromResult<IAccessProfileStore?>(new InMemoryAccessProfileStore());
}
