using Lari.AI.Core.Retrieval.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Retrieval.Domain;

public class ChunkingOptionsTests
{
    [Fact]
    public void CreateDefault_UsesMarkdownAwareWithAppSettingsCompatibleBounds()
    {
        var options = ChunkingOptions.CreateDefault();

        Assert.Equal(ChunkingStrategyKind.MarkdownAware, options.Strategy);
        Assert.Equal(500, options.MaxTokensPerChunk);
        Assert.Equal(0, options.OverlapTokens);
        Assert.Equal(0.85, options.SemanticBreakpointPercentile);
    }

    [Theory]
    [InlineData(ChunkingStrategyKind.SemanticSimilarity)]
    [InlineData(ChunkingStrategyKind.RecursiveCharacter)]
    public void With_KeepsStrategyAndOverridesTokenBounds(
        ChunkingStrategyKind strategy)
    {
        var options = ChunkingOptions.CreateDefault() with
        {
            Strategy = strategy,
            MaxTokensPerChunk = 1000,
            OverlapTokens = 100
        };

        Assert.Equal(strategy, options.Strategy);
        Assert.Equal(1000, options.MaxTokensPerChunk);
        Assert.Equal(100, options.OverlapTokens);
    }
}
