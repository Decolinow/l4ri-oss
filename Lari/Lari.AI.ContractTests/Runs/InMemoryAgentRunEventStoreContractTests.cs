using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Runs;

public sealed class InMemoryAgentRunEventStoreContractTests : AgentRunEventStoreContractTests
{
    protected override Task<IAgentRunEventStore?> CreateStoreAsync()
        => Task.FromResult<IAgentRunEventStore?>(new InMemoryAgentRunEventStore());
}
