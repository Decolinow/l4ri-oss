using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Billing.Catalog;

public sealed class MediaCostFormulaTests
{
    private static MediaCostResult Cost(string kind, MediaUsageMeasure measure, params (string Unit, decimal Price)[] prices)
        => MediaCostFormula.Compute(kind, "acme", prices.ToDictionary(pair => pair.Unit, pair => pair.Price), "USD", "override", measure);

    [Theory]
    [InlineData(PricingUnits.PerSecond, 0.5, 90, 45)]
    [InlineData(PricingUnits.PerMinute, 3, 90, 4.5)]
    [InlineData(PricingUnits.PerHour, 36, 90, 0.9)]
    public void DurationUnitsConvertTheSecondsOfTheCall(string unit, double price, double seconds, double expected)
        => Assert.Equal((decimal)expected, Cost("video", new MediaUsageMeasure(Seconds: (decimal)seconds, InputImages: 0), (unit, (decimal)price)).Cost!.TotalCost);

    [Fact]
    public void SpeechPer1KCharactersIsFractionalAndExact()
    {
        var cost = Cost("speech", new MediaUsageMeasure(Characters: 1_234), (PricingUnits.Per1KCharacters, 0.3m)).Cost!;

        Assert.Equal(0.3702m, cost.TotalCost);
        var line = Assert.Single(cost.Items);
        Assert.Equal(("speech:per_1k_characters", 1.234m, 0.3m), (line.Operation, line.Units, line.UnitCost));
    }

    [Fact]
    public void AdditiveUnitsAreAddedToTheBasis()
    {
        var cost = Cost(
            "video", new MediaUsageMeasure(Seconds: 10, InputImages: 2, Requests: 1),
            (PricingUnits.PerSecond, 0.5m), (PricingUnits.PerInputImage, 0.01m), (PricingUnits.PerRequest, 0.1m)).Cost!;

        Assert.Equal(5.12m, cost.TotalCost);
        Assert.Equal(3, cost.Items.Count);
    }

    [Fact]
    public void ImageTokensUseTheInputRateTheImageOutputRateAndThePlainOutputRateForReasoning()
    {
        var cost = Cost(
            "image", new MediaUsageMeasure(Images: 1, InputTokens: 2_000, OutputTokens: 1_000, ThinkingTokens: 500),
            (PricingUnits.Per1MInputTokens, 1m), (PricingUnits.Per1MImageOutputTokens, 30m), (PricingUnits.Per1MOutputTokens, 4m)).Cost!;

        // 0.002 + 0.03 + 0.002
        Assert.Equal(0.034m, cost.TotalCost);
    }

    [Fact]
    public void PerImageBeatsTokensWhenBothArePricedAndImagesAreKnown()
        => Assert.Equal(
            0.08m,
            Cost("image", new MediaUsageMeasure(Images: 2, InputTokens: 9_999_999), (PricingUnits.PerImage, 0.04m), (PricingUnits.Per1MInputTokens, 100m)).Cost!.TotalCost);

    [Fact]
    public void ACallThatDoesNotReportWhatThePriceNeedsIsUnpricedNotFree()
    {
        Assert.Contains("duration", Cost("video", new MediaUsageMeasure(), (PricingUnits.PerSecond, 1m)).UnpricedReason);
        Assert.Contains("no token usage", Cost("image", new MediaUsageMeasure(Images: 1), (PricingUnits.Per1MInputTokens, 1m)).UnpricedReason);
        Assert.Contains("input images", Cost("video", new MediaUsageMeasure(Seconds: 1), (PricingUnits.PerSecond, 1m), (PricingUnits.PerInputImage, 1m)).UnpricedReason);
        Assert.Contains("none of", Cost("image", new MediaUsageMeasure(Images: 1, InputTokens: 5), (PricingUnits.Per1MImageOutputTokens, 1m)).UnpricedReason);
    }

    [Fact]
    public void AUnitTheKindCannotUseIsNotPriced()
        => Assert.False(Cost("image", new MediaUsageMeasure(Images: 1, InputImages: 0), (PricingUnits.PerSecond, 1m)).IsPriced);

    [Fact]
    public void AnImagePricedPerMegapixelIsBilledOnItsPixels()
    {
        var cost = Cost("image", new MediaUsageMeasure(Images: 2, Megapixels: 2.359296m), (PricingUnits.PerMegapixel, 0.012m)).Cost!;

        var line = Assert.Single(cost.Items);
        Assert.Equal(("image:per_megapixel", 2.359296m, 0.012m), (line.Operation, line.Units, line.UnitCost));
        Assert.Equal(0.02831155m, cost.TotalCost); // 2.359296 x 0.012 = 0.028311552, rounded to 8 decimals
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    public void AnImagePricedPerMegapixelWithoutAKnownSizeIsUnpricedNotFree(double? megapixels)
    {
        var result = Cost("image", new MediaUsageMeasure(Images: 1, Megapixels: (decimal?)megapixels), (PricingUnits.PerMegapixel, 0.012m));

        Assert.False(result.IsPriced);
        Assert.Contains("pixel size", result.UnpricedReason);
    }

    [Fact]
    public void AnEditModelBilledOnProcessedMegapixelsCountsItsInputImagesToo()
    {
        var cost = Cost("image", new MediaUsageMeasure(Images: 1, InputImages: 2, Megapixels: 1m, InputMegapixels: 2.5m),
            (PricingUnits.PerMegapixel, 0.012m), (PricingUnits.PerInputMegapixel, 0.012m)).Cost!;

        Assert.Equal(["image:per_megapixel", "image:per_input_megapixel"], cost.Items.Select(line => line.Operation));
        Assert.Equal(0.042m, cost.TotalCost);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public void AnInputImageOfUnknownSizeLeavesAProcessedMegapixelCallUnpriced(int? inputImages)
    {
        var result = Cost("image", new MediaUsageMeasure(Images: 1, InputImages: inputImages, Megapixels: 1m),
            (PricingUnits.PerMegapixel, 0.012m), (PricingUnits.PerInputMegapixel, 0.012m));

        Assert.False(result.IsPriced);
        Assert.Contains("input images", result.UnpricedReason);
    }

    [Fact]
    public void ACallWithNoInputImageHasNoInputMegapixelsToBill()
    {
        var cost = Cost("image", new MediaUsageMeasure(Images: 1, InputImages: 0, Megapixels: 1m),
            (PricingUnits.PerMegapixel, 0.012m), (PricingUnits.PerInputMegapixel, 0.012m)).Cost!;

        Assert.Single(cost.Items);
        Assert.Equal(0.012m, cost.TotalCost);
    }

    [Theory]
    [InlineData("fal-ai/flux-2/edit")]
    [InlineData("fal-ai/flux-2/flash/edit")]
    public void TheCatalogBillsFalEditModelsOnInputAndOutputMegapixels(string model)
    {
        var entry = PricingCatalog.Embedded.Find("fal", model)!;

        Assert.Equal(entry.Prices[PricingUnits.PerMegapixel], entry.Prices[PricingUnits.PerInputMegapixel]);
    }

    [Fact]
    public void PerMegapixelCannotBeMixedWithPerImage()
        => Assert.NotNull(PricingKindUnits.Validate("image", [PricingUnits.PerImage, PricingUnits.PerMegapixel]));

    [Fact]
    public void VoiceIsPricedPerRequestOnly()
        => Assert.Equal(0.25m, Cost("voice", new MediaUsageMeasure(Requests: 1), (PricingUnits.PerRequest, 0.25m)).Cost!.TotalCost);

    [Fact]
    public void EveryKindOfTheCatalogHasAUnitRule()
        => Assert.All(PricingKinds.All, kind => Assert.NotEmpty(PricingKindUnits.For(kind)));

    [Theory]
    [InlineData("image", "per_image", true)]
    [InlineData("image", "per_megapixel", true)]
    [InlineData("image", "per_1m_cache_read_tokens", false)]
    [InlineData("speech", "per_1k_characters", true)]
    [InlineData("speech", "per_image", false)]
    [InlineData("transcription", "per_minute", true)]
    [InlineData("video", "per_second", true)]
    [InlineData("video", "per_1k_characters", false)]
    [InlineData("avatar", "per_input_image", false)]
    [InlineData("chat", "per_1m_audio_input_tokens", false)]
    [InlineData("chat", "per_1m_cache_write_1h_tokens", true)]
    [InlineData("embedding", "per_1m_output_tokens", false)]
    public void KindsAcceptOnlyTheUnitsTheirFormulaReads(string kind, string unit, bool valid)
        => Assert.Equal(valid, PricingKindUnits.Validate(kind, [unit]) is null);

    [Fact]
    public void AListMayNotMixTwoWaysOfBillingTheSameQuantity()
    {
        Assert.NotNull(PricingKindUnits.Validate("video", [PricingUnits.PerSecond, PricingUnits.PerMinute]));
        Assert.NotNull(PricingKindUnits.Validate("image", [PricingUnits.PerImage, PricingUnits.Per1MInputTokens]));
        Assert.NotNull(PricingKindUnits.Validate("speech", [PricingUnits.Per1KCharacters, PricingUnits.PerSecond]));
        Assert.Null(PricingKindUnits.Validate("video", [PricingUnits.PerSecond, PricingUnits.PerInputImage, PricingUnits.PerRequest]));
        Assert.Null(PricingKindUnits.Validate("image", [PricingUnits.Per1MInputTokens, PricingUnits.Per1MImageOutputTokens]));
    }

    [Fact]
    public void ATokenBilledSpeechModelWithoutTokenCountsIsUnpriced()
    {
        var result = MediaCostFormula.Compute(
            "speech",
            "openai",
            new Dictionary<string, decimal> { [PricingUnits.Per1MInputTokens] = 0.6m, [PricingUnits.Per1MAudioOutputTokens] = 12m },
            "USD",
            "catalog",
            new MediaUsageMeasure(Characters: 2500, Seconds: 30));

        Assert.Null(result.Cost);
    }

    [Fact]
    public void ModelKeysKeepTheRestOfAMultiSegmentId()
    {
        Assert.True(PricingModelKeys.Matches("anthropic/claude-x", "claude-x"));
        Assert.True(PricingModelKeys.Matches("alibaba/wan-3.0/image-to-video", "ALIBABA/wan-3.0/image-to-video"));
        Assert.False(PricingModelKeys.Matches("alibaba/wan-3.0/image-to-video", "alibaba/wan-3.0-prime/image-to-video"));
        Assert.False(PricingModelKeys.Matches("fal-ai/flux/dev", "fal-ai/flux/schnell"));
    }
}
