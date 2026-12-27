using Lari.AI.Core.Memory.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Memory.Domain;

public class MemoryConfigTests
{
    [Fact]
    public void CreateDefault_EnablesFullTextOnlyWithScoreMergeAndNoRerank()
    {
        var config = MemoryConfig.CreateDefault();

        Assert.Equal([MemoryTierKind.FullText], config.ActiveTiers);
        Assert.Equal(MemoryRankingStrategyKind.ScoreMerge, config.Strategy);
        Assert.Equal(20, config.TopKPerBackend);
        Assert.Equal(5, config.FinalTopK);
        Assert.Null(config.MinScore);
        Assert.Equal(0, config.RecencyHalfLifeHours);
        Assert.Equal(MemoryRetrievalLimits.DefaultImportanceWeight, config.ImportanceWeight);
        Assert.False(config.EnableCrossEncoderRerank);
        Assert.Null(config.RerankModelId);
        Assert.False(config.AutoInjectIntoContext);
        Assert.Null(config.AutoInjectTokenBudget);
    }

    [Fact]
    public void With_OverridesTiersRankingAndAutoInject()
    {
        var config = MemoryConfig.CreateDefault() with
        {
            ActiveTiers = [MemoryTierKind.FullText, MemoryTierKind.Vector, MemoryTierKind.Graph],
            Strategy = MemoryRankingStrategyKind.WeightedFusion,
            AutoInjectIntoContext = true,
            AutoInjectTokenBudget = 2000
        };

        Assert.Equal(
            [MemoryTierKind.FullText, MemoryTierKind.Vector, MemoryTierKind.Graph],
            config.ActiveTiers);
        Assert.Equal(MemoryRankingStrategyKind.WeightedFusion, config.Strategy);
        Assert.True(config.AutoInjectIntoContext);
        Assert.Equal(2000, config.AutoInjectTokenBudget);
    }
}
