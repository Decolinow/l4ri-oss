using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Billing;

public sealed class InMemoryBudgetReservationStoreContractTests : BudgetReservationStoreContractTests
{
    protected override Task<IBudgetReservationStore?> CreateStoreAsync()
        => Task.FromResult<IBudgetReservationStore?>(new InMemoryBudgetReservationStore());
}
