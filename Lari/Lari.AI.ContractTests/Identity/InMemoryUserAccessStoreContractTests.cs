using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Identity;

public sealed class InMemoryUserAccessStoreContractTests : UserAccessStoreContractTests
{
    protected override Task<IUserAccessStore?> CreateStoreAsync()
        => Task.FromResult<IUserAccessStore?>(new InMemoryUserAccessStore());
}
