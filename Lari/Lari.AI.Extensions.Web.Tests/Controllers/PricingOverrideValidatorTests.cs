using Lari.AI.Api.Controllers;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class PricingOverrideValidatorTests
{
    private static SavePricingOverrideRequest Chat(Dictionary<string, decimal>? prices = null, List<SavePricingOverrideTier>? tiers = null)
        => new("openrouter", "m", "chat", "USD", "why",
            prices ?? new() { ["per_1m_input_tokens"] = 1m, ["per_1m_output_tokens"] = 2m }, tiers);

    [Fact]
    public void AcceptsEveryDimensionOfAChatModelAndLongContextTiers()
    {
        var request = Chat(
            new()
            {
                ["per_1m_input_tokens"] = 1m, ["per_1m_output_tokens"] = 2m, ["per_1m_cache_read_tokens"] = 0m,
                ["per_1m_cache_write_tokens"] = 1.25m, ["per_1m_cache_write_1h_tokens"] = 2m
            },
            [new(200_000, new() { ["per_1m_input_tokens"] = 2m, ["per_1m_output_tokens"] = 4m })]);

        Assert.Null(PricingOverrideValidator.Validate(request));
        var stored = PricingOverrideValidator.ToOverride(Guid.NewGuid(), request, "admin", DateTimeOffset.UtcNow);
        Assert.Equal(1m, stored.PricePer1M);
        Assert.Equal(2m, stored.UnitPrices!["per_1m_cache_write_1h_tokens"]);
        Assert.Single(stored.Tiers!);
    }

    [Fact]
    public void RejectsUnknownUnitsInsteadOfDroppingThem()
        => Assert.Contains("per_galaxy", PricingOverrideValidator.Validate(
            Chat(new() { ["per_1m_input_tokens"] = 1m, ["per_1m_output_tokens"] = 2m, ["per_galaxy"] = 1m })));

    [Theory]
    [InlineData("image", "per_image", 0.04, true)]
    [InlineData("image", "per_image", -1, false)]
    [InlineData("image", "per_megapixel", 0.012, true)]
    [InlineData("video", "per_second", 0.5, true)]
    [InlineData("speech", "per_1k_characters", 0.3, true)]
    [InlineData("embedding", "per_1m_output_tokens", 1, false)]
    [InlineData("nonsense", "per_image", 1, false)]
    public void ChecksMediaAndEmbeddingShapes(string kind, string unit, double price, bool valid)
    {
        var prices = new Dictionary<string, decimal> { [unit] = (decimal)price };
        if (kind == "embedding") prices["per_1m_input_tokens"] = 1m;
        var request = new SavePricingOverrideRequest("p", "m", kind, null, "why", prices);

        Assert.Equal(valid, PricingOverrideValidator.Validate(request) is null);
    }

    [Theory]
    [InlineData("image", "per_second")]
    [InlineData("image", "per_1m_cache_read_tokens")]
    [InlineData("speech", "per_image")]
    [InlineData("video", "per_1k_characters")]
    [InlineData("avatar", "per_input_image")]
    [InlineData("chat", "per_1m_audio_input_tokens")]
    public void RejectsAUnitTheKindCannotUseInsteadOfStoringAPriceThatChangesNothing(string kind, string unit)
    {
        var prices = new Dictionary<string, decimal> { [unit] = 1m };
        if (kind == "chat") { prices["per_1m_input_tokens"] = 1m; prices["per_1m_output_tokens"] = 1m; }

        var problem = PricingOverrideValidator.Validate(new SavePricingOverrideRequest("p", "m", kind, null, "why", prices));

        Assert.Contains($"cannot be priced {unit.Replace('_', ' ')}", problem);
    }

    [Fact]
    public void RejectsTwoWaysOfBillingTheSameMediaQuantity()
    {
        Assert.NotNull(PricingOverrideValidator.Validate(new SavePricingOverrideRequest("p", "m", "video", null, "why", new() { ["per_second"] = 1m, ["per_minute"] = 60m })));
        Assert.Null(PricingOverrideValidator.Validate(new SavePricingOverrideRequest("p", "m", "video", null, "why", new() { ["per_second"] = 1m, ["per_request"] = 0.1m })));
    }

    [Fact]
    public void RequiresANoteAndSaneRangesAndOrderedTiers()
    {
        Assert.NotNull(PricingOverrideValidator.Validate(Chat() with { Note = " " }));
        Assert.NotNull(PricingOverrideValidator.Validate(Chat() with { Currency = "DOLLARS" }));
        Assert.NotNull(PricingOverrideValidator.Validate(Chat(new() { ["per_1m_input_tokens"] = 1m, ["per_1m_output_tokens"] = 20_000m })));
        Assert.NotNull(PricingOverrideValidator.Validate(Chat(new() { ["per_1m_input_tokens"] = 0.0000001m, ["per_1m_output_tokens"] = 1m })));
        Assert.NotNull(PricingOverrideValidator.Validate(Chat(tiers:
        [
            new(200_000, new() { ["per_1m_input_tokens"] = 2m, ["per_1m_output_tokens"] = 4m }),
            new(100_000, new() { ["per_1m_input_tokens"] = 2m, ["per_1m_output_tokens"] = 4m })
        ])));
    }
}
