using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Runs;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.Runs;

public sealed class MongoRunSamplingMappingTests
{
    [Fact]
    public void The_temperature_override_and_batch_setting_survive_the_document_mapping()
    {
        var run = new AgentRun(AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()),
            AgentRunState.Queued, "input", "tenant-1", DateTimeOffset.UtcNow)
        {
            TemperatureOverride = 0.3f,
            BatchProcessing = true,
            RequireApprovalForChanges = true
        };

        var mapped = MongoAgentRun.FromAgentRun(run).ToAgentRun();

        Assert.Equal(0.3f, mapped.TemperatureOverride);
        Assert.True(mapped.BatchProcessing);
        Assert.True(mapped.RequireApprovalForChanges);
    }
}
