using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryModuleEnablementStoreContractTests : ModuleEnablementStoreContractTests
{
    protected override Task<IModuleEnablementStore?> CreateStoreAsync()
        => Task.FromResult<IModuleEnablementStore?>(new InMemoryModuleEnablementStore());
}
