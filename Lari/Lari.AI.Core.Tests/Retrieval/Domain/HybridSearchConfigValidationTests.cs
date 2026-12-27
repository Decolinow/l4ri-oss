using Lari.AI.Core.Retrieval.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Retrieval.Domain;

public sealed class HybridSearchConfigValidationTests
{
    [Fact]
    public void TheDefaultConfigurationIsValid()
        => Assert.Null(HybridSearchConfigValidation.Validate(HybridSearchConfig.CreateDefault()));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(RagSearchLimits.MaxResultsCeiling + 1)]
    public void MaxResultsOutsideOneAndTheCeilingIsRefused(int maxResults)
        => Assert.Contains("MaxResults", HybridSearchConfigValidation.Validate(new HybridSearchConfig { MaxResults = maxResults }));

    [Theory]
    [InlineData(1)]
    [InlineData(RagSearchLimits.MaxResultsCeiling)]
    public void MaxResultsAtTheBoundsIsAccepted(int maxResults)
        => Assert.Null(HybridSearchConfigValidation.Validate(new HybridSearchConfig { MaxResults = maxResults }));

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void RrfKMustBeAFinitePositiveNumber(double rrfK)
        => Assert.Contains("RrfK", HybridSearchConfigValidation.Validate(new HybridSearchConfig { RrfK = rrfK }));

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void GraphRescoreWeightMustBeBetweenZeroAndOne(double weight)
        => Assert.Contains("GraphRescoreWeight", HybridSearchConfigValidation.Validate(new HybridSearchConfig { GraphRescoreWeight = weight }));

    [Theory]
    [InlineData(0)]
    [InlineData(0.25)]
    [InlineData(1)]
    public void GraphRescoreWeightAtTheBoundsIsAccepted(double weight)
        => Assert.Null(HybridSearchConfigValidation.Validate(new HybridSearchConfig { GraphRescoreWeight = weight }));

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void MinScoreMustBeFinite(double minScore)
        => Assert.Contains("MinScore", HybridSearchConfigValidation.Validate(new HybridSearchConfig { MinScore = minScore }));

    [Theory]
    [InlineData(-0.1, 0.25, 0.25)]
    [InlineData(0.5, -0.1, 0.25)]
    [InlineData(0.5, 0.25, -0.1)]
    [InlineData(double.NaN, 0.25, 0.25)]
    [InlineData(0.5, double.PositiveInfinity, 0.25)]
    [InlineData(0.5, 0.25, double.NaN)]
    public void WeightsMustBeFiniteAndNotNegative(double vector, double keyword, double graph)
        => Assert.Contains("weights", HybridSearchConfigValidation.Validate(new HybridSearchConfig { WeightVector = vector, WeightKeyword = keyword, WeightGraph = graph }));

    [Fact]
    public void AtLeastOneSourceMustBeEnabled()
        => Assert.Contains("at least one", HybridSearchConfigValidation.Validate(new HybridSearchConfig { VectorEnabled = false, KeywordEnabled = false, GraphEnabled = false }));

    [Theory]
    [InlineData(0, 0)]
    public void GraphVectorFusionNeedsAVectorOrGraphWeight(double vector, double graph)
        => Assert.Contains("GraphVector", HybridSearchConfigValidation.Validate(new HybridSearchConfig
        {
            FusionType = FusionStrategyKind.GraphVector,
            GraphEnabled = true,
            WeightVector = vector,
            WeightGraph = graph,
            WeightKeyword = 0.5
        }));

    [Fact]
    public void ZeroWeightsAreFineForTheOtherFusionStrategies()
    {
        Assert.Null(HybridSearchConfigValidation.Validate(new HybridSearchConfig { FusionType = FusionStrategyKind.ReciprocalRankFusion, WeightVector = 0, WeightKeyword = 0, WeightGraph = 0 }));
        Assert.Null(HybridSearchConfigValidation.Validate(new HybridSearchConfig { FusionType = FusionStrategyKind.GraphVector, GraphEnabled = true, WeightVector = 0, WeightGraph = 1 }));
    }

    [Fact]
    public void WeightedLinearFusionRefusesAllEnabledWeightsAtZero()
    {
        Assert.Contains("WeightedLinear", HybridSearchConfigValidation.Validate(new HybridSearchConfig { FusionType = FusionStrategyKind.WeightedLinear, WeightVector = 0, WeightKeyword = 0, WeightGraph = 0 }));
        Assert.Contains("WeightedLinear", HybridSearchConfigValidation.Validate(new HybridSearchConfig { FusionType = FusionStrategyKind.WeightedLinear, WeightVector = 0, WeightKeyword = 1 }));
        Assert.Null(HybridSearchConfigValidation.Validate(new HybridSearchConfig { FusionType = FusionStrategyKind.WeightedLinear, WeightVector = 0, WeightKeyword = 1, KeywordEnabled = true }));
    }
}
