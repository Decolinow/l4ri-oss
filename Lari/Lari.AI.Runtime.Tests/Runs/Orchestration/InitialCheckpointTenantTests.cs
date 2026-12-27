using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Orchestration;

public sealed class InitialCheckpointTenantTests
{
    [Theory]
    [InlineData(null, 7)]
    [InlineData("tenant-a", 7)]
    [InlineData("tenant-b", 0)]
    public async Task InitialCheckpoint_KeepsTheSequenceOfTheRunsOwnCheckpoint(string? storedTenant, long expected)
    {
        var store = new InMemoryRunCheckpointStore();
        var run = new AgentRun(AgentRunId.Create(), AgentId.Create(), AgentVersionId.Create(), AgentRunState.Queued, "hi", "tenant-a", DateTimeOffset.UtcNow);
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertAsync(new AgentRunCheckpoint(run.Id, AgentRunState.Running, 7, DateTimeOffset.UtcNow) { TenantId = storedTenant }, ct);

        var checkpoint = await AgentRunDispatch.InitialCheckpointAsync(store, run, ct);

        Assert.Equal(expected, checkpoint.LastSequence);
        Assert.Equal("tenant-a", checkpoint.TenantId);
    }
}
