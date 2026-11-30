using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryBudgetStoreContractTests : BudgetStoreContractTests
{
    protected override Task<IBudgetStore?> CreateStoreAsync()
        => Task.FromResult<IBudgetStore?>(new InMemoryBudgetStore());
}
