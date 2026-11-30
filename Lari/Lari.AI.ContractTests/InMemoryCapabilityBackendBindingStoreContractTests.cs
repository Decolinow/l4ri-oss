using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryCapabilityBackendBindingStoreContractTests : CapabilityBackendBindingStoreContractTests
{
    protected override Task<ICapabilityBackendBindingStore?> CreateStoreAsync()
        => Task.FromResult<ICapabilityBackendBindingStore?>(new InMemoryCapabilityBackendBindingStore());
}
