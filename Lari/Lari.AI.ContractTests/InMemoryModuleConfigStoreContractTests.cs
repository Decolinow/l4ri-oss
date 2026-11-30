using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryModuleConfigStoreContractTests : ModuleConfigStoreContractTests
{
    protected override Task<IModuleConfigStore?> CreateStoreAsync()
        => Task.FromResult<IModuleConfigStore?>(new InMemoryModuleConfigStore());
}
