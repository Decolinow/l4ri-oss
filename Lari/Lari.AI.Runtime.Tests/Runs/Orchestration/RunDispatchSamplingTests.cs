using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Runs.Orchestration;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Orchestration;

public class RunDispatchSamplingTests
{
    [Fact]
    public async Task DispatchAsync_ForwardsTheStoredTemperatureAndBatchSetting()
    {
        var run = new AgentRun(AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()),
            AgentRunState.Queued, "input", "tenant-1", DateTimeOffset.UtcNow)
        {
            TemperatureOverride = 0.3f,
            BatchProcessing = true
        };
        AgentRunRequest? sent = null;
        var runtime = new Mock<IAgentRuntime>();
        runtime.Setup(r => r.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Callback<AgentRunRequest, CancellationToken>((request, _) => sent = request)
            .Returns(AsyncEnumerable.Empty<AgentRunEvent>());

        await AgentRunDispatch.DispatchAsync(runtime.Object, run, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0.3f, sent!.TemperatureOverride);
        Assert.True(sent.BatchProcessing);
    }
}
