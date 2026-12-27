using Lari.AI.Core.Plans.Ports;
using Lari.AI.Runtime.Plans.InMemory;

namespace Lari.AI.ContractTests.Plans;

public sealed class InMemoryWorkPlanStoreContractTests : WorkPlanStoreContractTests
{
    protected override Task<IWorkPlanStore?> CreateStoreAsync() => Task.FromResult<IWorkPlanStore?>(new InMemoryWorkPlanStore());
}

public sealed class InMemoryPlanSettingsStoreContractTests : PlanSettingsStoreContractTests
{
    protected override Task<IPlanSettingsStore?> CreateStoreAsync() => Task.FromResult<IPlanSettingsStore?>(new InMemoryPlanSettingsStore());
}
