using Lari.AI.Core.Generation.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

/// <summary>The token usage of an image call: repeated per request, summed across requests.</summary>
public sealed class ImageUsageMeasureTests
{
    private static GeneratedImage Image(string? requestId, long? input, long? output)
        => new([1], "image/png", ProviderRequestId: requestId, Usage: input is null ? null : new GenerationUsage(input, output));

    [Fact]
    public void ImagesOfOneRequestCountTheRepeatedUsageOnce()
    {
        var measure = GenerationUsageMeasures.ForImages(
            new ImageGenerationResult([Image("r1", 10, 100), Image("r1", 10, 100), Image("r1", 10, 100)], "acme"));

        Assert.Equal(3, measure.Images);
        Assert.Equal(10, measure.InputTokens);
        Assert.Equal(100, measure.OutputTokens);
    }

    [Fact]
    public void ImagesWithoutARequestIdAreOneGroup()
    {
        var measure = GenerationUsageMeasures.ForImages(new ImageGenerationResult([Image(null, 10, 100), Image(" ", 10, 100)], "acme"));

        Assert.Equal(100, measure.OutputTokens);
    }

    [Fact]
    public void OneRequestPerImageSumsTheUsageOfEveryRequest()
    {
        var measure = GenerationUsageMeasures.ForImages(
            new ImageGenerationResult([Image("r1", 10, 100), Image("r2", 11, 120), Image("r3", null, null)], "acme"));

        Assert.Equal(21, measure.InputTokens);
        Assert.Equal(220, measure.OutputTokens);
    }

    [Fact]
    public void NoUsageStaysUnknown()
    {
        var measure = GenerationUsageMeasures.ForImages(new ImageGenerationResult([Image("r1", null, null)], "acme"));

        Assert.Null(measure.InputTokens);
        Assert.Null(measure.OutputTokens);
        Assert.Null(measure.ThinkingTokens);
    }
}
