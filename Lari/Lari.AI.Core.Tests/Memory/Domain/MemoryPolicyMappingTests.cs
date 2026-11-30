using System.Reflection;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Memory.Domain;

/// <summary>
/// The template shape (<see cref="MemoryConfig"/>) and the tenant/agent shape (<see cref="MemoryRankingPolicy"/>) must carry the same
/// retrieval fields, and converting one into the other must lose none: a field added to one type and forgotten by a copy is how a stored
/// setting silently went back to its default.
/// </summary>
public sealed class MemoryPolicyMappingTests
{
    private static MemoryConfig FullyPopulated() => new()
    {
        ActiveTiers = [MemoryTierKind.FullText, MemoryTierKind.Vector],
        Strategy = MemoryRankingStrategyKind.ReciprocalRankFusion,
        TopKPerBackend = 33,
        FinalTopK = 7,
        MinScore = 0.35,
        RecencyHalfLifeHours = 48,
        ImportanceWeight = 0.4,
        EnableCrossEncoderRerank = true,
        RerankModelId = "judge",
        AutoInjectIntoContext = true,
        AutoInjectTokenBudget = 1500,
        TierWeights = new Dictionary<string, double> { ["vector"] = 0.7, ["fulltext"] = 0.2 },
        RrfK = 25,
        RerankCandidates = 12,
        AutoInjectUsePreviousMessage = false
    };

    [Fact]
    public void EveryConfigPropertyHasARankingPolicyCounterpartExceptTheActiveTiers()
    {
        var policyProperties = typeof(MemoryRankingPolicy).GetProperties().Select(p => p.Name).ToHashSet();

        foreach (var property in typeof(MemoryConfig).GetProperties().Where(p => p.DeclaringType == typeof(MemoryConfig)))
        {
            if (property.Name is nameof(MemoryConfig.ActiveTiers))
            {
                continue;
            }

            Assert.True(policyProperties.Contains(property.Name), $"MemoryRankingPolicy has no '{property.Name}'.");
        }
    }

    [Fact]
    public void AConfigSurvivesTheRoundTripThroughARankingPolicy()
    {
        var config = FullyPopulated();

        var policy = config.ToRankingPolicy("tenant-a", new AgentId(Guid.NewGuid()));
        var back = MemoryConfig.CreateDefault().WithRanking(policy) with { ActiveTiers = config.ActiveTiers };

        foreach (var property in typeof(MemoryConfig).GetProperties().Where(p => p.DeclaringType == typeof(MemoryConfig)))
        {
            AssertSame(property, config, back);
        }
    }

    [Fact]
    public void ARankingPolicySurvivesTheRoundTripThroughAConfig()
    {
        var policy = FullyPopulated().ToRankingPolicy("tenant-a", null);

        var back = policy.ToConfig().ToRankingPolicy("tenant-a", null);

        foreach (var property in typeof(MemoryRankingPolicy).GetProperties()
                     .Where(p => p.Name is not (nameof(MemoryRankingPolicy.UpdatedAt) or nameof(MemoryRankingPolicy.UpdatedBy) or "EqualityContract")))
        {
            AssertSame(property, policy, back);
        }
    }

    [Fact]
    public void ADocumentStoredBeforeTheNewFieldsExistedStillLoadsWithTheirDefaults()
    {
        const string oldShape = """
            {"TenantId":"t","AgentId":null,"Strategy":1,"TopKPerBackend":40,"FinalTopK":9,"MinScore":0.2,
             "RecencyHalfLifeHours":12,"ImportanceWeight":0.3,"EnableCrossEncoderRerank":true,"RerankModelId":"x",
             "AutoInjectIntoContext":true,"AutoInjectTokenBudget":null,"UpdatedAt":"2026-01-01T00:00:00+00:00","UpdatedBy":"u"}
            """;

        var policy = JsonSerializer.Deserialize<MemoryRankingPolicy>(oldShape)!;

        Assert.Equal(MemoryRankingStrategyKind.RecencyImportance, policy.Strategy);
        Assert.Equal(40, policy.TopKPerBackend);
        Assert.Null(policy.TierWeights);
        Assert.Null(policy.RrfK);
        Assert.Null(policy.RerankCandidates);
        Assert.True(policy.AutoInjectUsePreviousMessage);
    }

    private static void AssertSame(PropertyInfo property, object expected, object actual)
    {
        var left = property.GetValue(expected);
        var right = property.GetValue(actual);
        if (left is IReadOnlyDictionary<string, double> leftWeights && right is IReadOnlyDictionary<string, double> rightWeights)
        {
            Assert.Equal(leftWeights.OrderBy(p => p.Key), rightWeights.OrderBy(p => p.Key));
            return;
        }

        if (left is IEnumerable<MemoryTierKind> leftTiers && right is IEnumerable<MemoryTierKind> rightTiers)
        {
            Assert.Equal(leftTiers, rightTiers);
            return;
        }

        Assert.True(Equals(left, right), $"'{property.Name}' was {left ?? "null"} and became {right ?? "null"}.");
    }
}
