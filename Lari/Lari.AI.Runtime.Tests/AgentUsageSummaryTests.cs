using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests;

public sealed class AgentUsageSummaryTests
{
    [Fact]
    public async Task TheLastRunAndTheRecentOnesAreCountedPerAgentOfTheTenant()
    {
        var ct = TestContext.Current.CancellationToken;
        IRunStore store = new InMemoryRunStore();
        var agent = new AgentId(Guid.NewGuid());
        var now = DateTimeOffset.UtcNow;

        AgentRun Run(DateTimeOffset at, string tenant)
            => new(AgentRunId.Create(), agent, new AgentVersionId(Guid.NewGuid()), AgentRunState.Completed, "hi", tenant, at);

        await store.CreateAsync(Run(now.AddDays(-40), "t1"), ct);
        await store.CreateAsync(Run(now.AddDays(-1), "t1"), ct);
        await store.CreateAsync(Run(now, "t2"), ct);

        var usage = (await store.SummarizeAgentUsageAsync("t1", now.AddDays(-30), ct))!;

        Assert.Equal(new AgentRunUsage(now.AddDays(-1), 1), usage[agent.Value]);
    }
}
