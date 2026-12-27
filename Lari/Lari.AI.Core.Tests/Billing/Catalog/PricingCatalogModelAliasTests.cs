using Lari.AI.Core.Billing.Catalog;
using Xunit;

namespace Lari.AI.Core.Tests.Billing.Catalog;

public sealed class PricingCatalogModelAliasTests
{
    private const string Sample = """
        {
          "schemaVersion": 1,
          "provider": "acme",
          "asOf": "2026-11-01",
          "currency": "USD",
          "sources": ["https://example.com/pricing"],
          "entries": [
            { "id": "chat-1", "displayName": "Chat 1", "kind": "chat", "status": "verified", "aliases": ["my-deployment", "chat-one"],
              "prices": { "per_1m_input_tokens": 3, "per_1m_output_tokens": 15 } },
            { "id": "embed-1", "displayName": "Embed 1", "kind": "embedding", "status": "verified", "aliases": ["vectors"],
              "prices": { "per_1m_input_tokens": 0.02 } },
            { "id": "img-1", "displayName": "Image", "kind": "image", "status": "verified", "aliases": ["pictures"],
              "prices": { "per_image": 0.04 } },
            { "id": "my-deployment-2", "displayName": "Own id", "kind": "chat", "status": "verified",
              "prices": { "per_1m_input_tokens": 9, "per_1m_output_tokens": 9 } }
          ]
        }
        """;

    private static PricingCatalog Catalog() => new([PricingCatalog.Parse(Sample)]);

    [Theory]
    [InlineData("my-deployment", "chat-1")]
    [InlineData("CHAT-ONE", "chat-1")]
    [InlineData("vectors", "embed-1")]
    [InlineData("pictures", "img-1")]
    [InlineData("chat-one-20261001", "chat-1")]
    [InlineData("us.chat-one", "chat-1")]
    [InlineData("my-deployment-2", "my-deployment-2")]
    public void AnAliasResolvesToItsEntry(string modelId, string expected)
        => Assert.Equal(expected, Catalog().Find("acme", modelId)?.Id);

    [Fact]
    public void AnAliasCarriesThePriceOfItsEntry()
    {
        Assert.Equal(3m, Catalog().GetModelPricing("acme", "my-deployment")!.PricePer1MInput);
        Assert.Equal(0.02m, Catalog().GetModelPricing("acme", "vectors")!.PricePer1MInput);
        Assert.Equal(0.04m, Catalog().GetUnitPrice("acme", "pictures", PricingUnits.PerImage));
    }

    [Theory]
    [InlineData("my-deploy")]
    [InlineData("chat-one-latest")]
    public void AnAliasNeverMatchesByPrefix(string modelId) => Assert.Null(Catalog().Find("acme", modelId));

    [Theory]
    [InlineData("chat-1")]
    [InlineData("VECTORS")]
    public void TheValidatorRefusesAnAliasThatNamesAnotherEntry(string alias)
    {
        var document = PricingCatalog.Parse(Sample.Replace("\"aliases\": [\"pictures\"]", $"\"aliases\": [\"{alias}\"]", StringComparison.Ordinal));

        Assert.Contains(PricingCatalogValidator.Validate(document), problem => problem.Contains(alias, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TheValidatorAcceptsDistinctAliases()
        => Assert.Empty(PricingCatalogValidator.Validate(PricingCatalog.Parse(Sample)));

    [Fact]
    public void TheBundledFilesHaveNoCollidingAlias()
        => Assert.All(PricingCatalog.ReadEmbeddedDocuments(), file => Assert.Empty(PricingCatalogValidator.Validate(file.Document)));
}
