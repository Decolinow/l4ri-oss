using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryGenerationUsageStoreContractTests : GenerationUsageStoreContractTests
{
    protected override Task<IGenerationUsageStore?> CreateStoreAsync()
        => Task.FromResult<IGenerationUsageStore?>(new InMemoryGenerationUsageStore());
}
