using Lari.AI.Core.Billing.Catalog;
using Xunit;

namespace Lari.AI.Core.Tests.Billing.Catalog;

public sealed class MediaVariantsTests
{
    private static PricingCatalogVariant V(string name, decimal perSecond = 0m, decimal perImage = 0m)
        => new(name, perSecond > 0 ? new Dictionary<string, decimal> { [PricingUnits.PerSecond] = perSecond } : new Dictionary<string, decimal> { [PricingUnits.PerImage] = perImage });

    [Theory]
    [InlineData("1080p with audio", "1080p+audio")]
    [InlineData("2K image", "2k")]
    [InlineData("batch 1K image", "1k+batch")]
    [InlineData("0.5K image", "0.5k")]
    [InlineData("0.50K image", "0.5k")]
    [InlineData("video+audio 1080p", "1080p+audio")]
    [InlineData("video only 720p", "720p+no-audio")]
    [InlineData("720p without audio", "720p+no-audio")]
    [InlineData("4K no audio", "4k+no-audio")]
    [InlineData("no audio", "no-audio")]
    [InlineData("native audio", "audio")]
    [InlineData("batch", "batch")]
    [InlineData("1080p+audio", "1080p+audio")]
    [InlineData("1920x1080", "1080p")]
    [InlineData("1080x1920", "1080p")]
    public void NormalizeReadsResolutionAudioAndBatch(string text, string expected)
        => Assert.Equal(expected, MediaVariants.Normalize(text));

    [Theory]
    [InlineData("1080p upsampled")]
    [InlineData("low 2K")]
    [InlineData("720p with input video")]
    [InlineData("Video continuation 1080p")]
    [InlineData("native audio and voice control")]
    [InlineData("batch/flex")]
    [InlineData("2048x2048 standard")]
    [InlineData("Image editing")]
    [InlineData("")]
    [InlineData(null)]
    public void NormalizeRefusesTextThatSaysMoreThanAVariant(string? text)
        => Assert.Null(MediaVariants.Normalize(text));

    [Fact]
    public void ForBuildsTheTextOfARequest()
    {
        Assert.Equal("1080p+audio", MediaVariants.For("1080p", audio: true));
        Assert.Equal("2k", MediaVariants.For("2K"));
        Assert.Equal("1k+batch", MediaVariants.For("1K", batch: true));
        Assert.Equal("no-audio", MediaVariants.For(null, audio: false));
        Assert.Equal("1080p", MediaVariants.For("1920x1080"));
        Assert.Null(MediaVariants.For(null));
        Assert.Null(MediaVariants.For("high"));
        Assert.Equal("audio", MediaVariants.For("1k/2k", audio: true));
    }

    [Fact]
    public void SelectPicksTheVariantWithTheSameResolutionAudioAndBatch()
    {
        var variants = new[] { V("720p", 0.2m), V("1080p without audio", 0.3m), V("1080p with audio", 0.4m), V("4K with audio", 0.6m), V("Video continuation 1080p", 0.9m) };

        Assert.Equal("1080p with audio", MediaVariants.Select(variants, "1080p+audio")!.Name);
        Assert.Equal("1080p without audio", MediaVariants.Select(variants, "1080p+no-audio")!.Name);
        Assert.Equal("720p", MediaVariants.Select(variants, "720p")!.Name);
        Assert.Null(MediaVariants.Select(variants, "1080p"));
        Assert.Null(MediaVariants.Select(variants, "480p"));
        Assert.Null(MediaVariants.Select(variants, null));
        Assert.Null(MediaVariants.Select(null, "720p"));
    }

    [Fact]
    public void SelectPrefersTheVariantThatListsFewestResolutions()
    {
        var variants = new[] { V("1K/2K image", perImage: 0.134m), V("2K image", perImage: 0.1m), V("4K image", perImage: 0.24m) };

        Assert.Equal("2K image", MediaVariants.Select(variants, "2k")!.Name);
        Assert.Equal("1K/2K image", MediaVariants.Select(variants, "1k")!.Name);
        Assert.Equal("4K image", MediaVariants.Select(variants, "4k")!.Name);
    }

    [Fact]
    public void SelectMatchesBatchVariants()
    {
        var variants = new[] { V("1K image", perImage: 0.0336m), new PricingCatalogVariant("batch tokens", new Dictionary<string, decimal> { [PricingUnits.Per1MInputTokens] = 0.1m }), V("batch 1K image", perImage: 0.0168m) };

        Assert.Equal("batch 1K image", MediaVariants.Select(variants, "1k+batch")!.Name);
        Assert.Equal("1K image", MediaVariants.Select(variants, "1k")!.Name);
    }

    [Fact]
    public void ApplyReplacesTheBillingPricesAndKeepsTheAdditiveOnesTheVariantDoesNotState()
    {
        var entry = new Dictionary<string, decimal>
        {
            [PricingUnits.PerSecond] = 0.08m,
            [PricingUnits.PerInputImage] = 0.01m
        };

        var prices = MediaVariants.Apply("video", entry, V("1080p", 0.25m));

        Assert.Equal(0.25m, prices[PricingUnits.PerSecond]);
        Assert.Equal(0.01m, prices[PricingUnits.PerInputImage]);
        Assert.Equal(2, prices.Count);
    }

    [Fact]
    public void ApplyDoesNotMixTheTokenPricesOfTheEntryIntoAPerImageVariant()
    {
        var entry = new Dictionary<string, decimal> { [PricingUnits.Per1MInputTokens] = 2m, [PricingUnits.Per1MImageOutputTokens] = 120m };

        var prices = MediaVariants.Apply("image", entry, V("2K image", perImage: 0.134m));

        Assert.Equal([PricingUnits.PerImage], prices.Keys);
    }
}
