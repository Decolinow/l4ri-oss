using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Generation.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

/// <summary>
/// A duration or character count of zero is how a client says "unknown"; it must leave a call unpriced, never billed as a priced zero.
/// </summary>
public sealed class GenerationUsageMeasuresUnknownTests
{
    private static MediaCostResult Price(string kind, MediaUsageMeasure measure, string unit)
        => MediaCostFormula.Compute(kind, "acme", new Dictionary<string, decimal> { [unit] = 0.5m }, "USD", "override", measure);

    [Fact]
    public void AVideoWithoutADuration_IsUnpricedNotFree()
    {
        var measure = GenerationUsageMeasures.ForVideo(new GeneratedVideo([1], "video/mp4", 0));

        Assert.Null(measure.Seconds);
        var result = Price("video", measure, PricingUnits.PerSecond);
        Assert.False(result.IsPriced);
        Assert.Contains("duration", result.UnpricedReason);
    }

    [Fact]
    public void AnAvatarWithoutADuration_IsUnpricedNotFree()
    {
        var measure = GenerationUsageMeasures.ForAvatar(new GeneratedTalkingAvatar([1], "video/mp4", 0));

        Assert.Null(measure.Seconds);
        Assert.False(Price("avatar", measure, PricingUnits.PerMinute).IsPriced);
    }

    [Fact]
    public void AProviderReportedZeroFallsBackToTheClipDuration_AndToUnknownWhenThatIsZeroToo()
    {
        Assert.Equal(7m, GenerationUsageMeasures.ForVideo(new GeneratedVideo([1], "video/mp4", 7) { Usage = new GenerationUsage(DurationSeconds: 0) }).Seconds);
        Assert.Null(GenerationUsageMeasures.ForVideo(new GeneratedVideo([1], "video/mp4", 0) { Usage = new GenerationUsage(DurationSeconds: 0) }).Seconds);
        Assert.Equal(4.5m, GenerationUsageMeasures.ForAvatar(new GeneratedTalkingAvatar([1], "video/mp4", 0, Usage: new GenerationUsage(DurationSeconds: 4.5))).Seconds);
    }

    [Fact]
    public void ASpeechResultWithZeroSecondsOrCharacters_IsUnknown()
    {
        var measure = GenerationUsageMeasures.ForSpeech(
            new SpeechSynthesisResult("k", "audio/wav", "acme", DurationSeconds: 0, Usage: new GenerationUsage(Characters: 0)),
            request: null);

        Assert.Null(measure.Seconds);
        Assert.Null(measure.Characters);
        Assert.False(Price("speech", measure, PricingUnits.PerSecond).IsPriced);
        Assert.False(Price("speech", measure, PricingUnits.Per1KCharacters).IsPriced);
    }

    [Fact]
    public void ATranscriptionOfZeroSeconds_IsUnpriced()
    {
        var measure = GenerationUsageMeasures.ForTranscription(0);

        Assert.Null(measure.Seconds);
        Assert.False(Price("transcription", measure, PricingUnits.PerMinute).IsPriced);
        Assert.Equal(30m, GenerationUsageMeasures.ForTranscription(30).Seconds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void TheFormulaItselfRefusesToBillANonPositiveDuration(int seconds)
    {
        var result = Price("video", new MediaUsageMeasure(Seconds: seconds, InputImages: 0), PricingUnits.PerSecond);

        Assert.False(result.IsPriced);
        Assert.Contains("duration", result.UnpricedReason);
    }

    [Fact]
    public void AKnownDurationStillPricesAsBefore()
        => Assert.Equal(5m, Price("video", GenerationUsageMeasures.ForVideo(new GeneratedVideo([1], "video/mp4", 10)), PricingUnits.PerSecond).Cost!.TotalCost);
}
