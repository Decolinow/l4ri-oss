using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Memory.Domain;

public class MemoryRankingPolicyTests
{
    [Fact]
    public void CreateDefault_UsesScoreMergeWithNoFusionOrRerankOrAutoInject()
    {
        var policy = MemoryRankingPolicy.CreateDefault("tenant-1");

        Assert.Equal("tenant-1", policy.TenantId);
        Assert.Null(policy.AgentId);
        Assert.Equal(MemoryRankingStrategyKind.ScoreMerge, policy.Strategy);
        Assert.Equal(20, policy.TopKPerBackend);
        Assert.Equal(5, policy.FinalTopK);
        Assert.Null(policy.MinScore);
        Assert.Equal(0, policy.RecencyHalfLifeHours);
        Assert.Equal(MemoryRetrievalLimits.DefaultImportanceWeight, policy.ImportanceWeight);
        Assert.False(policy.EnableCrossEncoderRerank);
        Assert.Null(policy.RerankModelId);
        Assert.False(policy.AutoInjectIntoContext);
        Assert.Null(policy.AutoInjectTokenBudget);
        Assert.Equal("system", policy.UpdatedBy);
    }

    [Fact]
    public void AgentScopedOverride_KeepsSameShapeAsGovernancePolicy()
    {
        var agentId = new AgentId(Guid.NewGuid());
        var policy = MemoryRankingPolicy.CreateDefault("tenant-1") with
        {
            AgentId = agentId,
            Strategy = MemoryRankingStrategyKind.ReciprocalRankFusion
        };

        Assert.Equal(agentId, policy.AgentId);
        Assert.Equal(MemoryRankingStrategyKind.ReciprocalRankFusion, policy.Strategy);
    }
}
