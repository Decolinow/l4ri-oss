using System.Text.Json;
using Lari.AI.Core.Billing.Catalog;
using Xunit;

namespace Lari.AI.Core.Tests.Billing.Catalog;

public sealed class PricingCatalogTests
{
    private const string Sample = """
        {
          "schemaVersion": 1,
          "provider": "acme",
          "aliases": ["acme-media"],
          "asOf": "2026-11-01",
          "currency": "USD",
          "sources": ["https://example.com/pricing"],
          "entries": [
            {
              "id": "chat-1", "displayName": "Chat 1", "kind": "chat", "status": "verified",
              "prices": { "per_1m_input_tokens": 3, "per_1m_output_tokens": 15, "per_1m_cache_read_tokens": 0.3, "per_1m_cache_write_tokens": 3.75, "per_1m_cache_write_1h_tokens": 6 },
              "tiers": [ { "minimumPromptTokens": 200001, "prices": { "per_1m_input_tokens": 6, "per_1m_output_tokens": 22.5, "per_1m_cache_read_tokens": 0.6 } } ],
              "sourceUrl": "https://example.com/pricing"
            },
            { "id": "tiered", "displayName": "Tiered", "kind": "chat", "status": "verified",
              "prices": { "per_1m_input_tokens": 1, "per_1m_output_tokens": 4, "per_1m_cache_read_tokens": 0.1 },
              "serviceTiers": [
                { "tier": "priority", "status": "verified", "prices": { "per_1m_input_tokens": 1.75, "per_1m_output_tokens": 7, "per_1m_cache_read_tokens": 0.175 } },
                { "tier": "flex", "status": "verified", "prices": { "per_1m_input_tokens": 0.5 } },
                { "tier": "reserved", "status": "unverified", "unverifiedReason": "No per-token price", "prices": {} }
              ],
              "sourceUrl": "https://example.com/pricing" },
            { "id": "embed-1", "displayName": "Embed 1", "kind": "embedding", "status": "verified",
              "prices": { "per_1m_input_tokens": 0.02 }, "sourceUrl": "https://example.com/pricing" },
            { "id": "free-chat", "displayName": "Free", "kind": "chat", "status": "verified", "free": true,
              "prices": { "per_1m_input_tokens": 0, "per_1m_output_tokens": 0 }, "sourceUrl": "https://example.com/pricing" },
            { "id": "img-1", "displayName": "Image", "kind": "image", "status": "verified",
              "prices": { "per_image": 0.04 }, "sourceUrl": "https://example.com/pricing" },
            { "id": "tts-1", "displayName": "TTS", "kind": "speech", "status": "verified",
              "prices": { "per_1k_characters": 0.015 }, "sourceUrl": "https://example.com/pricing" },
            { "id": "mystery", "displayName": "Mystery", "kind": "chat", "status": "unverified",
              "unverifiedReason": "No public price", "prices": {} },
            { "id": "chat-no-output", "displayName": "Half", "kind": "chat", "status": "verified",
              "prices": { "per_1m_input_tokens": 1 }, "sourceUrl": "https://example.com/pricing" }
          ]
        }
        """;

    private static PricingCatalog Catalog() => new([PricingCatalog.Parse(Sample)]);

    [Fact]
    public void ChatEntryMapsAllTokenRatesAndTiers()
    {
        var pricing = Catalog().GetModelPricing("acme", "chat-1");

        Assert.NotNull(pricing);
        Assert.Equal("chat-1", pricing.ModelName);
        Assert.Equal(3m, pricing.PricePer1MInput);
        Assert.Equal(15m, pricing.PricePer1MOutput);
        Assert.Equal(0.3m, pricing.PricePer1MCacheRead);
        Assert.Equal(3.75m, pricing.PricePer1MCacheWrite);
        Assert.Equal(6m, pricing.PricePer1MCacheWrite1h);
        Assert.Equal("USD", pricing.Currency);
        var tier = Assert.Single(pricing.Tiers!);
        Assert.Equal(200_001, tier.MinimumPromptTokens);
        Assert.Equal(6m, tier.PricePer1MInput);
        Assert.Equal(22.5m, tier.PricePer1MOutput);
        Assert.Equal(0.6m, tier.PricePer1MCacheRead);
        Assert.Null(tier.PricePer1MCacheWrite);
    }

    [Fact]
    public void ServiceTierRowsBecomeFullPricesPerTier()
    {
        var pricing = Catalog().GetModelPricing("acme", "tiered")!;

        Assert.Same(pricing, pricing.ForServiceTier(null));
        Assert.Same(pricing, pricing.ForServiceTier(""));
        Assert.Same(pricing, pricing.ForServiceTier("DEFAULT"));
        var priority = pricing.ForServiceTier("priority")!;
        Assert.Equal(1.75m, priority.PricePer1MInput);
        Assert.Equal(7m, priority.PricePer1MOutput);
        Assert.Equal(0.175m, priority.PricePer1MCacheRead);
        Assert.Equal("USD", priority.Currency);
        // The base price is untouched by the tier rows.
        Assert.Equal(1m, pricing.PricePer1MInput);
    }

    [Fact]
    public void ATierWithoutAUsableRowHasNoPriceNeverTheStandardOne()
    {
        var pricing = Catalog().GetModelPricing("acme", "tiered")!;

        Assert.Null(pricing.ForServiceTier("flex")); // a row without an output rate is not usable
        Assert.Null(pricing.ForServiceTier("reserved")); // unverified
        Assert.Null(pricing.ForServiceTier("something-new"));
        Assert.Null(Catalog().GetModelPricing("acme", "chat-1")!.ForServiceTier("priority"));
    }

    [Fact]
    public void AnEntryWithoutServiceTiersStaysValidAndHasNone()
    {
        var entry = Catalog().Find("acme", "chat-1")!;
        Assert.Null(entry.ServiceTiers);
        Assert.Null(Catalog().GetModelPricing("acme", "chat-1")!.ServiceTierPrices);
    }

    [Fact]
    public void EmbeddingEntryHasInputPriceAndZeroOutput()
    {
        var pricing = Catalog().GetModelPricing("acme", "embed-1");

        Assert.NotNull(pricing);
        Assert.Equal(0.02m, pricing.PricePer1MInput);
        Assert.Equal(0m, pricing.PricePer1MOutput);
    }

    [Fact]
    public void FreeModelIsAnExplicitZeroPrice()
    {
        var pricing = Catalog().GetModelPricing("acme", "free-chat");

        Assert.NotNull(pricing);
        Assert.Equal(0m, pricing.PricePer1MInput);
        Assert.Equal(0m, pricing.PricePer1MOutput);
    }

    [Theory]
    [InlineData("acme", "mystery")]
    [InlineData("acme", "does-not-exist")]
    [InlineData("nobody", "chat-1")]
    [InlineData("acme", "img-1")]
    [InlineData("acme", "chat-no-output")]
    [InlineData("", "chat-1")]
    [InlineData("acme", "")]
    public void UnknownUnverifiedOrNonTokenModelsResolveAsNullNeverZero(string provider, string model)
    {
        Assert.Null(Catalog().GetModelPricing(provider, model));
    }

    [Fact]
    public void UnverifiedEntryIsFoundButHasNoUnitPrice()
    {
        var catalog = Catalog();

        var entry = catalog.Find("acme", "mystery");
        Assert.NotNull(entry);
        Assert.False(entry.IsVerified);
        Assert.Null(catalog.GetUnitPrice("acme", "mystery", PricingUnits.Per1MInputTokens));
    }

    [Fact]
    public void LookupIsCaseInsensitiveAndAcceptsAliases()
    {
        var catalog = Catalog();

        Assert.NotNull(catalog.GetModelPricing("ACME", "CHAT-1"));
        Assert.NotNull(catalog.GetModelPricing("acme-media", "chat-1"));
        Assert.Equal(8, catalog.GetEntries("acme-media").Count);
        Assert.Empty(catalog.GetEntries("nobody"));
    }

    [Fact]
    public void UnitPricesServeGenerationModels()
    {
        var catalog = Catalog();

        Assert.Equal(0.04m, catalog.GetUnitPrice("acme", "img-1", PricingUnits.PerImage));
        Assert.Null(catalog.GetUnitPrice("acme", "img-1", PricingUnits.PerSecond));
        var generation = PricingCatalog.ToGenerationPricing(catalog.Find("acme", "tts-1"), PricingUnits.Per1KCharacters, "speech");
        Assert.NotNull(generation);
        Assert.Equal(0.015m, generation.UnitCost);
        Assert.Equal("speech", generation.Operation);
        Assert.Null(PricingCatalog.ToGenerationPricing(catalog.Find("acme", "mystery"), PricingUnits.PerImage, "image"));
    }

    [Fact]
    public void StatusReportsAgeAndStaleness()
    {
        var catalog = Catalog();

        var fresh = catalog.GetStatus(new DateOnly(2026, 11, 24), 120);
        Assert.Equal(new DateOnly(2026, 11, 1), fresh.OldestAsOf);
        Assert.Equal(23, fresh.OldestAgeDays);
        Assert.False(fresh.IsStale);

        var stale = catalog.GetStatus(new DateOnly(2027, 3, 2), 120);
        Assert.Equal(121, stale.OldestAgeDays);
        Assert.True(stale.IsStale);
        Assert.True(Assert.Single(stale.Providers).IsStale);
        Assert.Equal(7, stale.Providers[0].VerifiedCount);
        Assert.Equal(1, stale.Providers[0].UnverifiedCount);
    }

    [Fact]
    public void DuplicateProviderOrAliasIsRejected()
    {
        var document = PricingCatalog.Parse(Sample);

        Assert.Throws<ArgumentException>(() => new PricingCatalog([document, document]));
        Assert.Throws<ArgumentException>(() => new PricingCatalog([document, document with { Provider = "other" }]));
    }

    [Fact]
    public void InvalidJsonIsRejected()
    {
        Assert.ThrowsAny<JsonException>(() => PricingCatalog.Parse("{ not json"));
        Assert.Throws<JsonException>(() => PricingCatalog.Parse("null"));
    }

    [Theory]
    [InlineData("2026-12-31T23:59:59Z", 1, "0.5")]
    [InlineData("2027-01-01T00:00:00Z", 2, "1")]
    public void AScheduledPriceTakesOverOnItsDay(string now, int input, string batch)
    {
        var document = PricingCatalog.Parse("""
            { "schemaVersion": 1, "provider": "acme", "asOf": "2026-12-01", "currency": "USD", "sources": ["https://example.com"],
              "entries": [ { "id": "m", "displayName": "M", "kind": "chat", "status": "verified", "sourceUrl": "https://example.com",
                "prices": { "per_1m_input_tokens": 1, "per_1m_output_tokens": 4 },
                "variants": [ { "name": "batch", "prices": { "per_1m_input_tokens": 0.5, "per_1m_output_tokens": 2 } } ],
                "scheduledPrices": [ { "effectiveFrom": "2027-01-01",
                  "prices": { "per_1m_input_tokens": 2, "per_1m_output_tokens": 8 },
                  "variants": [ { "name": "batch", "prices": { "per_1m_input_tokens": 1, "per_1m_output_tokens": 4 } } ] } ] } ] }
            """);
        var catalog = new PricingCatalog([document], new FixedTime(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture)));

        var price = catalog.GetModelPricing("acme", "m")!;

        Assert.Equal(input, price.PricePer1MInput);
        Assert.Equal(decimal.Parse(batch, System.Globalization.CultureInfo.InvariantCulture), price.ForServiceTier("batch")!.PricePer1MInput);
        Assert.Equal(input, catalog.GetUnitPrice("acme", "m", PricingUnits.Per1MInputTokens));
        Assert.Equal(input, Assert.Single(catalog.GetEntries("acme")).Prices[PricingUnits.Per1MInputTokens]);
        // A row of the old year keeps the old price after the change.
        Assert.Equal(1m, price.AtDate(new DateOnly(2026, 12, 15)).PricePer1MInput);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void EmbeddedCatalogResolvesKnownPricesAndKeepsUnknownUnknown()
    {
        var catalog = PricingCatalog.Embedded;

        var sonnet = catalog.GetModelPricing("anthropic", "claude-sonnet-5-5");
        Assert.NotNull(sonnet);
        Assert.Equal(2m, sonnet.PricePer1MInput);
        Assert.Equal(10m, sonnet.PricePer1MOutput);
        Assert.Equal(0.1m, sonnet.PricePer1MCacheRead);

        var sonnet56 = catalog.GetModelPricing("anthropic", "claude-sonnet-5-6");
        Assert.Equal((2m, 10m, 0.1m), (sonnet56!.PricePer1MInput, sonnet56.PricePer1MOutput, sonnet56.PricePer1MCacheRead!.Value));

        var opus56 = catalog.GetModelPricing("anthropic", "claude-opus-5-6");
        Assert.Equal((4m, 20m, 0.2m), (opus56!.PricePer1MInput, opus56.PricePer1MOutput, opus56.PricePer1MCacheRead!.Value));

        var haiku = catalog.GetModelPricing("anthropic", "claude-haiku-5-5");
        Assert.Equal(100_001, Assert.Single(haiku!.Tiers!).MinimumPromptTokens);

        Assert.Null(catalog.GetModelPricing("anthropic", "claude-not-a-model"));
        Assert.Null(catalog.GetModelPricing("heygen", "avatar-iv"));
        Assert.NotNull(catalog.GetModelPricing("openrouter", "anthropic/claude-sonnet-5.5"));
    }

    [Fact]
    public void EveryShippedUnknownPriceSaysWhyAndSince()
    {
        static bool Dated(string? value) => value is not null && System.Text.RegularExpressions.Regex.IsMatch(value, @"\d{4}-\d{2}-\d{2}");

        var catalog = PricingCatalog.Embedded;
        var entries = catalog.Providers.SelectMany(provider => catalog.GetEntries(provider.Provider)).ToArray();

        Assert.NotEmpty(entries);
        Assert.Empty(entries
            .Where(entry => !entry.IsVerified)
            .Where(entry => string.IsNullOrWhiteSpace(entry.UnverifiedReason) || !(Dated(entry.AsOf) || Dated(entry.UnverifiedReason)))
            .Select(entry => entry.Id));
        Assert.Empty(entries
            .SelectMany(entry => (entry.ServiceTiers ?? []).Where(tier => !tier.IsVerified).Select(tier => (entry, tier)))
            .Where(row => string.IsNullOrWhiteSpace(row.tier.UnverifiedReason) || !(Dated(row.entry.AsOf) || Dated(row.tier.UnverifiedReason)))
            .Select(row => $"{row.entry.Id} ({row.tier.Tier})"));
    }

    [Fact]
    public void HeyGenEnginesWithoutAPublishedRateStayUnknown()
    {
        var catalog = PricingCatalog.Embedded;

        Assert.Equal(4.83m, catalog.GetUnitPrice("heygen-media", "avatar_iv", PricingUnits.PerMinute));
        Assert.NotNull(catalog.GetUnitPrice("heygen", "heygen-video", PricingUnits.PerMinute));
        foreach (var engine in new[] { "avatar_iii", "avatar_v", "heygen-avatar-6", "heygen-avatar-6-turbo" })
        {
            Assert.False(catalog.Find("heygen", engine)!.IsVerified);
            Assert.Null(catalog.GetUnitPrice("heygen", engine, PricingUnits.PerMinute));
        }
    }

    [Theory]
    [InlineData("google-gemini-media", "gemini-3.1-flash-image")]
    [InlineData("google-imagen", "imagen-4.0-generate-001")]
    [InlineData("google-veo", "veo-3.1-generate-001")]
    [InlineData("google", "gemini-2.5-flash")]
    [InlineData("amazon", "amazon.nova-pro-v1:0")]
    [InlineData("openai-media", "gpt-image-2")]
    [InlineData("openai-speech", "gpt-4o-mini-tts")]
    [InlineData("elevenlabs-media", "eleven_v3")]
    [InlineData("fal-media", "fal-ai/kling-video/v2.6/pro/image-to-video")]
    [InlineData("runway-media", "gen4.5")]
    public void AdapterModuleNamesResolveToTheirCatalogFile(string provider, string model)
    {
        Assert.NotNull(PricingCatalog.Embedded.Find(provider, model));
    }
}
