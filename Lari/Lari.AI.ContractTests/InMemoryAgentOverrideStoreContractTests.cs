using Lari.AI.Core.Agents.Ports;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryAgentOverrideStoreContractTests : AgentOverrideStoreContractTests
{
    protected override Task<IAgentOverrideStore?> CreateStoreAsync()
        => Task.FromResult<IAgentOverrideStore?>(new InMemoryAgentOverrideStore());
}
