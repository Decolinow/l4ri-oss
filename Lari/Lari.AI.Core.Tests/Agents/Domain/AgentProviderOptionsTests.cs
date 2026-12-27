using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Modules.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Agents.Domain;

public sealed class AgentProviderOptionsTests
{
    private static ModuleDescriptor Descriptor() => new("demo", ModuleCategory.ModelProvider, "Demo")
    {
        Parameters =
        [
            new ModuleParameterDefinition("ApiKey", "API key", null, true, true) { AgentOverridable = true },
            new ModuleParameterDefinition("BaseUrl", "Base URL", null, false, false) { Type = ModuleParameterType.Url, AgentOverridable = true },
            new ModuleParameterDefinition("Managed", "Managed", null, false, false) { Type = ModuleParameterType.Bool, AgentOverridable = true, IsReadOnly = true },
            new ModuleParameterDefinition("Untyped", "Untyped", null, false, false) { AgentOverridable = true },
            new ModuleParameterDefinition("NotFlagged", "Not flagged", null, false, false) { Type = ModuleParameterType.Bool },
            new ModuleParameterDefinition("PromptCaching", "Prompt caching", null, false, false, "false") { Type = ModuleParameterType.Bool, AgentOverridable = true },
            new ModuleParameterDefinition("CacheTtl", "Cache TTL", null, false, false, "5m") { Type = ModuleParameterType.Enum, AllowedValues = [new("5m"), new("1h")], AgentOverridable = true },
            new ModuleParameterDefinition("MaxOutputTokens", "Max output tokens", null, false, false, "4096") { Type = ModuleParameterType.Int, Min = 1, Max = 100000, AgentOverridable = true, AgentOverrideCeiling = true },
            new ModuleParameterDefinition("Budget", "Budget", null, false, false) { Type = ModuleParameterType.Int, Min = 1024, AgentOverridable = true },
        ]
    };

    private static Dictionary<string, string> Options(params (string Key, string Value)[] pairs)
        => pairs.ToDictionary(pair => pair.Key, pair => pair.Value);

    [Fact]
    public void Evaluate_ChecksAModelScopedKeyLikeItsParameterAndKeepsTheScope()
    {
        var result = AgentProviderOptions.Evaluate(
            Descriptor(),
            Options(("promptcaching|claude-opus-4", "TRUE"), ("CacheTtl", "1h"), ("PromptCaching|m2", "maybe"), ("Gone|m1", "1"), ("Budget|", "2048")));

        Assert.Equal("true", result.Applied["PromptCaching|claude-opus-4"]);
        Assert.Equal("1h", result.Applied["CacheTtl"]);
        Assert.Equal(2, result.Applied.Count);
        Assert.Contains(result.Issues, issue => issue.Kind == AgentProviderOptionIssueKind.Invalid);
        Assert.Contains(result.Issues, issue => issue.Kind == AgentProviderOptionIssueKind.Unknown);
        Assert.Contains(result.Issues, issue => issue.Kind == AgentProviderOptionIssueKind.TooLarge);
    }

    [Fact]
    public void Evaluate_AppliesTheCeilingToAModelScopedValue()
    {
        var result = AgentProviderOptions.Evaluate(
            Descriptor(),
            Options(("MaxOutputTokens|m1", "9000")),
            effective: new Dictionary<string, string> { ["MaxOutputTokens"] = "4096" },
            ceiling: AgentProviderCeilingBehavior.Clamp);

        Assert.Equal("4096", result.Applied["MaxOutputTokens|m1"]);
        Assert.Equal(AgentProviderOptionIssueKind.AboveLimit, Assert.Single(result.Issues).Kind);
    }

    [Fact]
    public void ForModel_KeepsUnscopedKeysAndLetsTheMatchingScopeWin()
    {
        var options = Options(("CacheTtl", "5m"), ("PromptCaching|M1", "true"), ("PromptCaching|m2", "false"), ("CacheTtl|m2", "1h"));

        var forM1 = AgentProviderOptions.ForModel(options, "m1")!;
        var forM2 = AgentProviderOptions.ForModel(options, " m2 ")!;
        var forNone = AgentProviderOptions.ForModel(options, null)!;

        Assert.Equal(("true", "5m"), (forM1["PromptCaching"], forM1["CacheTtl"]));
        Assert.Equal(("false", "1h"), (forM2["PromptCaching"], forM2["CacheTtl"]));
        Assert.Equal(["CacheTtl"], forNone.Keys.ToArray());
        Assert.Null(AgentProviderOptions.ForModel(Options(("PromptCaching|m2", "true")), "m1"));
        Assert.Null(AgentProviderOptions.ForModel(null, "m1"));
    }

    [Fact]
    public void Overridable_ListsOnlyFlaggedTypedWritableNonSecretNonUrlParameters()
    {
        var names = AgentProviderOptions.Overridable(Descriptor()).Select(parameter => parameter.Name).ToArray();

        Assert.Equal(["PromptCaching", "CacheTtl", "MaxOutputTokens", "Budget"], names);
    }

    [Theory]
    [InlineData("ApiKey")]
    [InlineData("BaseUrl")]
    [InlineData("Managed")]
    [InlineData("Untyped")]
    [InlineData("NotFlagged")]
    public void Evaluate_RejectsASecretAnEndpointAReadOnlyAnUntypedAndAnUnflaggedParameter(string key)
    {
        var result = AgentProviderOptions.Evaluate(Descriptor(), Options((key, "x")));

        Assert.Empty(result.Applied);
        Assert.Equal(AgentProviderOptionIssueKind.NotOverridable, Assert.Single(result.Issues).Kind);
    }

    [Fact]
    public void Evaluate_RejectsAnUnknownKey()
    {
        var result = AgentProviderOptions.Evaluate(Descriptor(), Options(("Gone", "1")));

        Assert.Equal(AgentProviderOptionIssueKind.Unknown, Assert.Single(result.Issues).Kind);
    }

    [Fact]
    public void Evaluate_ChecksTypeRangeAndChoices()
    {
        var result = AgentProviderOptions.Evaluate(
            Descriptor(),
            Options(("PromptCaching", "maybe"), ("CacheTtl", "2h"), ("MaxOutputTokens", "0"), ("Budget", "100")));

        Assert.Empty(result.Applied);
        Assert.Equal(4, result.Issues.Count);
        Assert.All(result.Issues, issue => Assert.Equal(AgentProviderOptionIssueKind.Invalid, issue.Kind));
    }

    [Fact]
    public void Evaluate_NormalisesKeyCaseAndValues()
    {
        var result = AgentProviderOptions.Evaluate(
            Descriptor(), Options(("promptcaching", " TRUE "), ("cachettl", "1H"), ("maxoutputtokens", "2000")));

        Assert.True(result.IsClean);
        Assert.Equal("true", result.Applied["PromptCaching"]);
        Assert.Equal("1h", result.Applied["CacheTtl"]);
        Assert.Equal("2000", result.Applied["MaxOutputTokens"]);
    }

    [Fact]
    public void Evaluate_TreatsAnEmptyValueAsNotOverridden()
    {
        var result = AgentProviderOptions.Evaluate(Descriptor(), Options(("PromptCaching", " "), ("CacheTtl", "")));

        Assert.True(result.IsClean);
        Assert.Empty(result.Applied);
    }

    [Fact]
    public void Evaluate_NeverAppliesAHostPinnedParameter()
    {
        var result = AgentProviderOptions.Evaluate(
            Descriptor(), Options(("PromptCaching", "true")), isHostPinned: name => name == "PromptCaching");

        Assert.Empty(result.Applied);
        Assert.Equal(AgentProviderOptionIssueKind.HostPinned, Assert.Single(result.Issues).Kind);
    }

    [Fact]
    public void Evaluate_RejectsAValueAboveTheOperatorLimitAtSaveTime()
    {
        var effective = new Dictionary<string, string> { ["MaxOutputTokens"] = "4096" };

        var result = AgentProviderOptions.Evaluate(
            Descriptor(), Options(("MaxOutputTokens", "8000")), effective: effective, ceiling: AgentProviderCeilingBehavior.Reject);

        Assert.Empty(result.Applied);
        Assert.Equal(AgentProviderOptionIssueKind.AboveLimit, Assert.Single(result.Issues).Kind);
    }

    [Fact]
    public void Evaluate_ClampsAValueAboveTheOperatorLimitAtRunTime()
    {
        var effective = new Dictionary<string, string> { ["MaxOutputTokens"] = "4096" };

        var result = AgentProviderOptions.Evaluate(
            Descriptor(), Options(("MaxOutputTokens", "8000")), effective: effective, ceiling: AgentProviderCeilingBehavior.Clamp);

        Assert.Equal("4096", result.Applied["MaxOutputTokens"]);
        Assert.Equal(AgentProviderOptionIssueKind.AboveLimit, Assert.Single(result.Issues).Kind);
    }

    [Fact]
    public void Evaluate_AllowsLoweringALimit()
    {
        var effective = new Dictionary<string, string> { ["MaxOutputTokens"] = "4096" };

        var result = AgentProviderOptions.Evaluate(Descriptor(), Options(("MaxOutputTokens", "1000")), effective: effective);

        Assert.True(result.IsClean);
        Assert.Equal("1000", result.Applied["MaxOutputTokens"]);
    }

    [Fact]
    public void Evaluate_AParameterWithoutACeilingFlagMayExceedTheEffectiveValue()
    {
        var effective = new Dictionary<string, string> { ["Budget"] = "2048" };

        var result = AgentProviderOptions.Evaluate(Descriptor(), Options(("Budget", "9000")), effective: effective);

        Assert.True(result.IsClean);
    }

    [Fact]
    public void Evaluate_BoundsTheNumberAndLengthOfOptions()
    {
        var tooMany = Enumerable.Range(0, AgentProviderOptions.MaxOptions + 1).ToDictionary(i => $"K{i}", _ => "1");
        Assert.Equal(AgentProviderOptionIssueKind.TooLarge, Assert.Single(AgentProviderOptions.Evaluate(Descriptor(), tooMany).Issues).Kind);

        var longValue = AgentProviderOptions.Evaluate(Descriptor(), Options(("PromptCaching", new string('x', 600))));
        Assert.Equal(AgentProviderOptionIssueKind.TooLarge, Assert.Single(longValue.Issues).Kind);
    }

    [Fact]
    public void CanonicalKey_IsStableAndEmptyForNoOptions()
    {
        Assert.Equal(string.Empty, AgentProviderOptions.CanonicalKey(null));
        Assert.Equal(string.Empty, AgentProviderOptions.CanonicalKey(new Dictionary<string, string>()));
        Assert.Equal(
            AgentProviderOptions.CanonicalKey(Options(("B", "2"), ("A", "1"))),
            AgentProviderOptions.CanonicalKey(Options(("A", "1"), ("B", "2"))));
        Assert.NotEqual(
            AgentProviderOptions.CanonicalKey(Options(("A", "1"))),
            AgentProviderOptions.CanonicalKey(Options(("A", "2"))));
    }
}
