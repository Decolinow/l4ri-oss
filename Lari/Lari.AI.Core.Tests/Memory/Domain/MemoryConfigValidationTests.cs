using Lari.AI.Core.Memory.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Memory.Domain;

public sealed class MemoryConfigValidationTests
{
    private static string? Validate(Func<MemoryConfig, MemoryConfig> change, IReadOnlyCollection<string>? clients = null, bool requireTiers = false)
        => MemoryConfigValidation.Validate(change(MemoryConfig.CreateDefault()), clients, requireTiers);

    [Fact]
    public void TheDefaultConfigurationIsValid() => Assert.Null(Validate(config => config));

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public void TopKPerBackendIsBoundedByTheBackendLimit(int value)
        => Assert.Contains("between 1 and 50", Validate(config => config with { TopKPerBackend = value }));

    [Theory]
    [InlineData(0)]
    [InlineData(21)]
    public void FinalTopKIsBoundedByTheServiceLimit(int value)
        => Assert.Contains("between 1 and 20", Validate(config => config with { FinalTopK = value }));

    [Fact]
    public void TheLimitsAreAcceptedAtTheirEdges()
        => Assert.Null(Validate(config => config with { TopKPerBackend = 50, FinalTopK = 20, RerankCandidates = 50, RrfK = 1000, AutoInjectTokenBudget = 4000 }));

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    public void MinScoreMustBeBetweenZeroAndOne(double value)
        => Assert.Contains("MinScore", Validate(config => config with { MinScore = value }));

    [Fact]
    public void AnUnknownStrategyIsRefused()
        => Assert.Contains("Unknown ranking strategy", Validate(config => config with { Strategy = (MemoryRankingStrategyKind)99 }));

    [Theory]
    [InlineData(0)]
    [InlineData(4001)]
    public void TheAutoInjectBudgetHasADocumentedCap(int value)
        => Assert.Contains("4000", Validate(config => config with { AutoInjectTokenBudget = value }));

    [Theory]
    [InlineData(0)]
    [InlineData(1001)]
    public void RrfKIsBounded(int value)
        => Assert.Contains("RrfK", Validate(config => config with { RrfK = value }));

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public void RerankCandidatesAreBounded(int value)
        => Assert.Contains("RerankCandidates", Validate(config => config with { RerankCandidates = value }));

    [Fact]
    public void ATemplateMustListATier()
        => Assert.Contains("at least one tier", Validate(config => config with { ActiveTiers = [] }, requireTiers: true));

    [Fact]
    public void ARankingPolicyDoesNotListTiersSoEmptyIsNotAnError()
        => Assert.Null(Validate(config => config with { ActiveTiers = [] }, requireTiers: false));

    [Fact]
    public void TheRerankModelMustBeARegisteredChatClientWhenTheListIsKnown()
    {
        Assert.Contains("not a registered chat client", Validate(config => config with { RerankModelId = "ghost" }, ["openai", "anthropic"]));
        Assert.Null(Validate(config => config with { RerankModelId = "OpenAI" }, ["openai", "anthropic"]));
        Assert.Null(Validate(config => config with { RerankModelId = "ghost" }, clients: null));
    }

    [Fact]
    public void TierWeightsAreValidated()
    {
        Assert.Contains("unknown tier", Validate(config => config with { TierWeights = new Dictionary<string, double> { ["graphs"] = 0.5 } }));
        Assert.Contains("between 0 and 1", Validate(config => config with { TierWeights = new Dictionary<string, double> { ["vector"] = 1.5 } }));
        Assert.Contains("between 0 and 1", Validate(config => config with { TierWeights = new Dictionary<string, double> { ["vector"] = double.NaN } }));
        Assert.Null(Validate(config => config with { TierWeights = new Dictionary<string, double> { ["vector"] = 0.7, ["fulltext"] = 0.3 } }));
    }

    [Fact]
    public void AllActiveTiersAtWeightZeroIsRefusedForATemplate()
    {
        var error = Validate(
            config => config with
            {
                ActiveTiers = [MemoryTierKind.FullText, MemoryTierKind.Vector],
                TierWeights = new Dictionary<string, double> { ["fulltext"] = 0, ["vector"] = 0 }
            },
            requireTiers: true);

        Assert.Contains("weight above 0", error);
    }

    [Fact]
    public void ATierWithoutAWeightTakesItsDefaultSoItCountsAsPositive()
    {
        var error = Validate(
            config => config with
            {
                ActiveTiers = [MemoryTierKind.FullText, MemoryTierKind.Vector],
                TierWeights = new Dictionary<string, double> { ["fulltext"] = 0 }
            },
            requireTiers: true);

        Assert.Null(error);
    }
}
