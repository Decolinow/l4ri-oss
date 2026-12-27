using System.Text.Json;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Runtime.Billing.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

public sealed class PricingCatalogFilesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "lari-catalog-" + Guid.NewGuid().ToString("N"));

    public PricingCatalogFilesTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private static string Json(string provider, string asOf, decimal input)
        => JsonSerializer.Serialize(new
        {
            schemaVersion = 1, provider, asOf, currency = "USD", sources = new[] { "https://example.com" },
            entries = new[]
            {
                new
                {
                    id = "m1", displayName = "M1", kind = "chat", status = "verified", free = false,
                    prices = new Dictionary<string, decimal> { ["per_1m_input_tokens"] = input, ["per_1m_output_tokens"] = 2m },
                    sourceUrl = "https://example.com"
                }
            }
        });

    [Fact]
    public void AFolderOfFilesIsLaidOverTheBundledCatalogAndABrokenFileIsSkipped()
    {
        File.WriteAllText(Path.Combine(_folder, "anthropic.json"), Json("anthropic", "2099-01-01", 7m));
        File.WriteAllText(Path.Combine(_folder, "broken.json"), "{ not json");

        var catalog = PricingCatalogFiles.Overlay(PricingCatalog.Embedded, _folder);

        Assert.Equal(7m, catalog.GetUnitPrice("anthropic", "m1", PricingUnits.Per1MInputTokens));
        Assert.NotNull(catalog.Find("openai", "gpt-4o") ?? catalog.GetEntries("openai").FirstOrDefault());
        Assert.Equal(PricingCatalog.Embedded.Providers.Count, catalog.Providers.Count);
    }

    [Fact]
    public void NoPathOrAMissingPathKeepsTheBundledCatalog()
    {
        Assert.Same(PricingCatalog.Embedded, PricingCatalogFiles.Overlay(PricingCatalog.Embedded, null));
        Assert.Same(PricingCatalog.Embedded, PricingCatalogFiles.Overlay(PricingCatalog.Embedded, Path.Combine(_folder, "missing")));
    }
}
