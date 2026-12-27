using Lari.AI.Core.Billing.Catalog;
using Xunit;

namespace Lari.AI.Core.Tests.Billing.Catalog;

/// <summary>An operator's external price file wins over the bundled one only when it is valid and newer.</summary>
public sealed class PricingCatalogExternalTests
{
    private static PricingCatalogDocument Doc(string provider, string asOf, decimal input = 1m, decimal output = 2m, string model = "model-x", string[]? aliases = null)
        => new(
            1, provider, aliases, asOf, "USD", ["https://example.com/prices"], null,
            [new PricingCatalogEntry(
                model, "Model X", PricingKinds.Chat, PricingCatalogEntry.Verified, null, false,
                new Dictionary<string, decimal> { [PricingUnits.Per1MInputTokens] = input, [PricingUnits.Per1MOutputTokens] = output },
                null, null, "https://example.com/prices", null, null)]);

    private static PricingCatalog Bundled() => new([Doc("acme", "2026-01-01"), Doc("other", "2026-01-01")]);

    [Fact]
    public void ANewerValidFileReplacesTheBundledProvider()
    {
        var bundled = Bundled();

        var result = bundled.WithExternal([("acme.json", Doc("acme", "2026-06-01", input: 5m))]);

        Assert.Equal(1, result.AppliedFiles);
        Assert.Equal(5m, result.Catalog.GetUnitPrice("acme", "model-x", PricingUnits.Per1MInputTokens));
        Assert.Equal(1m, bundled.GetUnitPrice("acme", "model-x", PricingUnits.Per1MInputTokens));
        Assert.Equal(1m, result.Catalog.GetUnitPrice("other", "model-x", PricingUnits.Per1MInputTokens));
    }

    [Fact]
    public void AnOlderOrSameDateFileIsLeftOut()
    {
        var result = Bundled().WithExternal([("same.json", Doc("acme", "2026-01-01", input: 9m)), ("old.json", Doc("acme", "2025-01-01", input: 9m))]);

        Assert.Equal(0, result.AppliedFiles);
        Assert.Equal(1m, result.Catalog.GetUnitPrice("acme", "model-x", PricingUnits.Per1MInputTokens));
        Assert.Equal(2, result.Notes.Count(note => note.Contains("not used", StringComparison.Ordinal)));
    }

    [Fact]
    public void AnInvalidFileIsLeftOutWithItsReason()
    {
        var bad = Doc("acme", "2026-06-01", input: -1m);

        var result = Bundled().WithExternal([("bad.json", bad)]);

        Assert.Equal(0, result.AppliedFiles);
        Assert.Contains("negative", Assert.Single(result.Notes));
    }

    [Fact]
    public void AFileWithPricesInAnotherCurrencyIsRefusedWithAClearReason()
    {
        var eur = Doc("acme", "2026-06-01", input: 5m) with { Currency = "EUR" };

        var problems = PricingCatalogValidator.Validate(eur);
        var result = Bundled().WithExternal([("eur.json", eur)]);

        Assert.Contains("currency 'EUR' is not supported", Assert.Single(problems));
        Assert.Contains("USD", problems[0]);
        Assert.Equal(0, result.AppliedFiles);
        Assert.Contains("currency 'EUR'", Assert.Single(result.Notes));
        Assert.Empty(PricingCatalogValidator.Validate(Doc("acme", "2026-06-01") with { Currency = " usd " }));
    }

    [Fact]
    public void AFileForAnUnknownProviderIsAddedAndAnAliasClashIsRefused()
    {
        var result = Bundled().WithExternal([
            ("new.json", Doc("newcomer", "2026-06-01")),
            ("clash.json", Doc("third", "2026-06-01", aliases: ["acme"]))]);

        Assert.Equal(1, result.AppliedFiles);
        Assert.NotNull(result.Catalog.Find("newcomer", "model-x"));
        Assert.Null(result.Catalog.Find("third", "model-x"));
    }

    [Fact]
    public void TheBundledFilesPassTheValidator()
    {
        foreach (var (fileName, document) in PricingCatalog.ReadEmbeddedDocuments())
        {
            Assert.True(PricingCatalogValidator.Validate(document).Count == 0, fileName + ": " + string.Join("; ", PricingCatalogValidator.Validate(document)));
        }
    }
}
