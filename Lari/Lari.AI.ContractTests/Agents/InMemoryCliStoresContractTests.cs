using Lari.AI.Core.Agents.Ports;
using Lari.AI.Runtime.Agents.Execution.Cli;

namespace Lari.AI.ContractTests.Agents;

public sealed class InMemoryCliApprovalStoreContractTests : CliApprovalStoreContractTests
{
    protected override Task<ICliApprovalStore?> CreateStoreAsync(TimeProvider clock) =>
        Task.FromResult<ICliApprovalStore?>(new InMemoryCliApprovalStore(clock));
}

public sealed class InMemoryCliSessionStoreContractTests : CliSessionStoreContractTests
{
    protected override Task<ICliSessionStore?> CreateStoreAsync(TimeProvider clock) =>
        Task.FromResult<ICliSessionStore?>(new InMemoryCliSessionStore(clock));
}
