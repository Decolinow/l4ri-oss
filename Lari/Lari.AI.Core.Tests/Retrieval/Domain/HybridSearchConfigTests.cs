using System.Text.Json;
using Lari.AI.Core.Retrieval.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Retrieval.Domain;

public class HybridSearchConfigTests
{
    [Fact]
    public void CreateDefault_EnablesVectorOnlyWithRrfFusionAndNoRerank()
    {
        var config = HybridSearchConfig.CreateDefault();

        Assert.True(config.VectorEnabled);
        Assert.False(config.KeywordEnabled);
        Assert.False(config.GraphEnabled);
        Assert.Equal(FusionStrategyKind.ReciprocalRankFusion, config.FusionType);
        Assert.Equal(60, config.RrfK);
        Assert.Equal(0.50, config.WeightVector);
        Assert.Equal(0.25, config.WeightKeyword);
        Assert.Equal(0.25, config.WeightGraph);
        Assert.Equal(5, config.MaxResults);
        Assert.False(config.RerankerEnabled);
        Assert.Equal(RerankerKind.None, config.RerankerKind);
        Assert.Null(config.RerankModelId);
        Assert.Null(config.MinScore);
    }

    [Fact]
    public void MinScore_ARecordStoredWithoutTheFieldLoadsWithoutAFloor()
    {
        const string stored = "{\"vectorEnabled\":true,\"keywordEnabled\":false,\"maxResults\":5,\"rrfK\":60}";

        var config = JsonSerializer.Deserialize<HybridSearchConfig>(stored, JsonSerializerOptions.Web)!;

        Assert.Null(config.MinScore);
    }

    [Fact]
    public void MinScore_RoundTripsThroughJson()
    {
        var json = JsonSerializer.Serialize(HybridSearchConfig.CreateDefault() with { MinScore = 0.25 }, JsonSerializerOptions.Web);

        Assert.Contains("\"minScore\":0.25", json);
        Assert.Equal(0.25, JsonSerializer.Deserialize<HybridSearchConfig>(json, JsonSerializerOptions.Web)!.MinScore);
    }

    [Fact]
    public void MaxResultsCeiling_IsTwenty_AndTheDefaultMaxResultsIsWithinIt()
    {
        Assert.Equal(20, RagSearchLimits.MaxResultsCeiling);
        Assert.InRange(HybridSearchConfig.CreateDefault().MaxResults, 1, RagSearchLimits.MaxResultsCeiling);
    }

    [Fact]
    public void With_OverridesOnlyRequestedMembers()
    {
        var config = HybridSearchConfig.CreateDefault() with
        {
            GraphEnabled = true,
            FusionType = FusionStrategyKind.WeightedLinear,
            RerankerEnabled = true,
            RerankerKind = RerankerKind.ChatModel
        };

        Assert.True(config.GraphEnabled);
        Assert.Equal(FusionStrategyKind.WeightedLinear, config.FusionType);
        Assert.True(config.RerankerEnabled);
        Assert.Equal(RerankerKind.ChatModel, config.RerankerKind);
        Assert.True(config.VectorEnabled);
        Assert.Equal(60, config.RrfK);
    }
}
