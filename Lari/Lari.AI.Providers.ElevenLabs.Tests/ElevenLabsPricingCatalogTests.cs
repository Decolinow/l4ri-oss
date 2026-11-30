using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Providers.ElevenLabs.Configuration;
using Xunit;

namespace Lari.AI.Providers.ElevenLabs.Tests;

public sealed class ElevenLabsPricingCatalogTests
{
    [Fact]
    public void DefaultSpeechModelHasAPricePer1KCharacters()
    {
        var price = PricingCatalog.Embedded.GetUnitPrice(
            "elevenlabs-media", ElevenLabsOptions.DefaultModelId, PricingUnits.Per1KCharacters);

        Assert.NotNull(price);
        Assert.True(price > 0);
    }

    [Fact]
    public void VoiceDesignModelIsListedButItsPriceStaysUnknown()
    {
        var entry = PricingCatalog.Embedded.Find("elevenlabs", ElevenLabsOptions.DefaultDesignModelId);

        Assert.NotNull(entry);
        Assert.False(entry.IsVerified);
        Assert.Empty(entry.Prices);
        Assert.Null(PricingCatalog.Embedded.GetUnitPrice("elevenlabs", ElevenLabsOptions.DefaultDesignModelId, PricingUnits.Per1KCharacters));
    }
}
