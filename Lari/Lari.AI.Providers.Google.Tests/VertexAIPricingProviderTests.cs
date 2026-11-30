using Lari.AI.Providers.Google.Pricing;
using Xunit;

namespace Lari.AI.Providers.Google.Tests;

/// <summary>
/// Tests <see cref="VertexAIPricingProvider.ParseVertexAIEntries"/> against a
/// fixed fixture shaped like LiteLLM's
/// <c>model_prices_and_context_window.json</c>, so no network call is
/// needed to verify the filtering/conversion/prefix-stripping logic.
/// </summary>
public sealed class VertexAIPricingProviderTests
{
    private static Dictionary<string, LiteLlmModelEntry> Fixture() => new()
    {
        // vertex_ai-language-models: Gemini, keyed without a "vertex_ai/" prefix.
        ["gemini-2.0-flash"] = new LiteLlmModelEntry
        {
            LitellmProvider = "vertex_ai-language-models",
            Mode = "chat",
            InputCostPerToken = 0.0000001m,
            OutputCostPerToken = 0.0000004m,
            CacheReadInputTokenCost = 0.000000025m
        },
        // vertex_ai-anthropic_models: Claude on Vertex, prefixed.
        ["vertex_ai/claude-3-5-sonnet"] = new LiteLlmModelEntry
        {
            LitellmProvider = "vertex_ai-anthropic_models",
            Mode = "chat",
            InputCostPerToken = 0.000003m,
            OutputCostPerToken = 0.000015m
        },
        // Direct Gemini API (Google AI Studio) — a different product; must
        // be excluded even though the model names overlap.
        ["gemini/gemini-2.0-flash"] = new LiteLlmModelEntry
        {
            LitellmProvider = "gemini",
            Mode = "chat",
            InputCostPerToken = 0.0000001m,
            OutputCostPerToken = 0.0000004m
        },
        ["vertex_ai/text-embedding-004"] = new LiteLlmModelEntry
        {
            LitellmProvider = "vertex_ai-language-models",
            Mode = "embedding",
            InputCostPerToken = 0.00000002m,
            OutputCostPerToken = 0m
        }
    };

    [Fact]
    public void ParseVertexAIEntries_IncludesChatAndEmbeddingModesForVertexOnly()
    {
        var pricing = VertexAIPricingProvider.ParseVertexAIEntries(Fixture()).ToList();

        Assert.Equal(3, pricing.Count);
        Assert.Contains(pricing, p => p.ModelName == "gemini-2.0-flash");
        Assert.Contains(pricing, p => p.ModelName == "claude-3-5-sonnet");
        Assert.DoesNotContain(pricing, p => p.ModelName == "gemini/gemini-2.0-flash");
        Assert.Contains(pricing, p => p.ModelName == "text-embedding-004" && p.PricePer1MInput == 0.02m);
    }

    [Fact]
    public void ParseVertexAIEntries_StripsTheVertexAiKeyPrefixButNotTheGeminiOne()
    {
        var pricing = VertexAIPricingProvider.ParseVertexAIEntries(Fixture()).ToList();

        Assert.DoesNotContain(pricing, p => p.ModelName.StartsWith("vertex_ai/"));
        Assert.Contains(pricing, p => p.ModelName == "claude-3-5-sonnet");
    }

    [Fact]
    public void ParseVertexAIEntries_ConvertsPerTokenCostToPer1M()
    {
        var pricing = VertexAIPricingProvider.ParseVertexAIEntries(Fixture())
            .Single(p => p.ModelName == "gemini-2.0-flash");

        Assert.Equal(0.100m, pricing.PricePer1MInput);
        Assert.Equal(0.400m, pricing.PricePer1MOutput);
        Assert.Equal(0.025m, pricing.PricePer1MCacheRead);
        Assert.Equal("USD", pricing.Currency);
    }

    [Fact]
    public void OfficialSeedUsesConfiguredRegionAndDatedPriceChanges()
    {
        var beforeNewRate = VertexAIPricingProvider.BuildOfficialSeedPricing(
                new DateTimeOffset(2026, 11, 30, 23, 59, 0, TimeSpan.Zero), "us-central1")
            .ToDictionary(item => item.ModelName);
        var afterNewRate = VertexAIPricingProvider.BuildOfficialSeedPricing(
                new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), "us-central1")
            .ToDictionary(item => item.ModelName);
        var global = VertexAIPricingProvider.BuildOfficialSeedPricing(
                new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), "global")
            .ToDictionary(item => item.ModelName);

        Assert.Equal(2.20m, beforeNewRate["gemini-4-carbon"].PricePer1MInput);
        Assert.Equal(4.40m, afterNewRate["gemini-4-carbon"].PricePer1MInput);
        Assert.Equal(4m, global["gemini-4-carbon"].PricePer1MInput);
        Assert.Equal(1.65m, afterNewRate["gemini-4-hydrogen"].PricePer1MInput);
        Assert.Equal(3.30m, beforeNewRate["gemini-4-neon"].PricePer1MInput);
        Assert.Equal(16.50m, beforeNewRate["gemini-4-neon"].PricePer1MOutput);
        Assert.Equal(0.15m, global["gemini-4-neon"].PricePer1MCacheRead);
        Assert.Equal(1.25m, beforeNewRate["gemini-2.5-pro"].PricePer1MInput);
        Assert.Equal(0.30m, beforeNewRate["gemini-2.5-flash"].PricePer1MInput);
        Assert.Equal(0.15m, beforeNewRate["gemini-2.0-flash"].PricePer1MInput);
        Assert.Equal(0.025m, beforeNewRate["text-embedding-004"].PricePer1MInput);
        Assert.DoesNotContain(beforeNewRate.Keys, model => model.EndsWith("cyber-permissive", StringComparison.Ordinal));
        Assert.Equal(4.40m, afterNewRate["gemini-4-carbon-cyber-permissive"].PricePer1MInput);
        Assert.Equal(0.025m, global["text-embedding-004"].PricePer1MInput);
    }
}
