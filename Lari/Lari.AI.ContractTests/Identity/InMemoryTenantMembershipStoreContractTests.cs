using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Identity;

public sealed class InMemoryTenantMembershipStoreContractTests : TenantMembershipStoreContractTests
{
    protected override Task<ITenantMembershipStore?> CreateStoreAsync()
        => Task.FromResult<ITenantMembershipStore?>(new InMemoryTenantMembershipStore());
}
