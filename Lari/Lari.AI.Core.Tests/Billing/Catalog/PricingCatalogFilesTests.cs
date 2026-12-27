using System.Globalization;
using System.Text.Json;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Billing.Catalog;

/// <summary>Validates every bundled provider file against the rules in <c>pricing-catalog.schema.json</c>.</summary>
public sealed class PricingCatalogFilesTests
{
    private static readonly IReadOnlyList<(string FileName, PricingCatalogDocument Document)> Files =
        PricingCatalog.ReadEmbeddedDocuments();

    public static TheoryData<string> FileNames()
    {
        var data = new TheoryData<string>();
        foreach (var file in Files) data.Add(file.FileName);
        return data;
    }

    [Fact]
    public void TheCatalogShipsTheExpectedProviderFiles()
    {
        var names = Files.Select(file => file.Document.Provider).ToHashSet(StringComparer.Ordinal);
        foreach (var required in new[]
                 {
                     "anthropic", "amazon-bedrock", "openrouter", "vertex-ai", "google-gemini", "openai",
                     "elevenlabs", "fal", "runway", "heygen", "pollinations", "zai"
                 })
        {
            Assert.Contains(required, names);
        }
    }

    /// <summary>An unknown price counts as nothing under a spend cap, so each one says why and since when.</summary>
    [Theory]
    [MemberData(nameof(FileNames))]
    public void EveryUnverifiedEntrySaysWhyAndSinceWhen(string fileName)
    {
        var entries = Files.Single(file => file.FileName == fileName).Document.Entries;
        Assert.All(entries.Where(entry => !entry.IsVerified), entry =>
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.UnverifiedReason), $"{entry.Id} has no reason");
            Assert.True(
                entry.AsOf is not null || System.Text.RegularExpressions.Regex.IsMatch(entry.UnverifiedReason!, @"\d{4}-\d{2}-\d{2}"),
                $"{entry.Id} has no date");
        });
    }

    [Theory]
    [MemberData(nameof(FileNames))]
    public void FileNameMatchesProviderAndHeaderIsValid(string fileName)
    {
        var document = Files.Single(file => file.FileName == fileName).Document;
        Assert.Equal($"{document.Provider}.json", fileName);
        Assert.Equal(1, document.SchemaVersion);
        Assert.Matches("^[a-z0-9][a-z0-9-]*$", document.Provider);
        Assert.Equal("USD", document.Currency);
        AssertDate(document.AsOf);
        Assert.NotEmpty(document.Sources);
        Assert.All(document.Sources, AssertHttps);
        Assert.All(document.Aliases ?? [], alias => Assert.Matches("^[a-z0-9][a-z0-9-]*$", alias));
        Assert.NotEmpty(document.Entries);
    }

    [Theory]
    [MemberData(nameof(FileNames))]
    public void EveryEntryFollowsTheSchemaRules(string fileName)
    {
        var document = Files.Single(file => file.FileName == fileName).Document;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var previous = string.Empty;
        foreach (var entry in document.Entries)
        {
            var where = $"{fileName}:{entry.Id}";
            Assert.False(string.IsNullOrWhiteSpace(entry.Id), where);
            Assert.True(ids.Add(entry.Id), $"Duplicate id {where}");
            Assert.True(string.CompareOrdinal(previous, entry.Id) <= 0, $"Entries must be sorted by id: {where}");
            previous = entry.Id;
            Assert.False(string.IsNullOrWhiteSpace(entry.DisplayName), where);
            Assert.Contains(entry.Kind, PricingKinds.All);
            Assert.True(entry.IsVerified || entry.Status == PricingCatalogEntry.Unverified, $"Bad status {where}");

            AssertPrices(entry.Prices, entry.Free, where);
            if (entry.IsVerified)
            {
                Assert.NotEmpty(entry.Prices);
                Assert.False(string.IsNullOrWhiteSpace(entry.SourceUrl), $"Verified entry without source {where}");
                if (entry.Kind == PricingKinds.Chat && !entry.Free)
                {
                    Assert.True(entry.Prices.ContainsKey(PricingUnits.Per1MInputTokens), $"Chat without input price {where}");
                    Assert.True(entry.Prices.ContainsKey(PricingUnits.Per1MOutputTokens), $"Chat without output price {where}");
                }

                if (entry.Kind == PricingKinds.Embedding)
                {
                    Assert.True(entry.Prices.ContainsKey(PricingUnits.Per1MInputTokens), $"Embedding without input price {where}");
                }
            }
            else
            {
                Assert.Empty(entry.Prices);
                Assert.False(string.IsNullOrWhiteSpace(entry.UnverifiedReason), $"Unverified entry without reason {where}");
            }

            if (entry.SourceUrl is not null) AssertHttps(entry.SourceUrl);
            if (entry.AsOf is not null) AssertDate(entry.AsOf);
            foreach (var tier in entry.Tiers ?? [])
            {
                Assert.True(tier.MinimumPromptTokens > 0, where);
                Assert.NotEmpty(tier.Prices);
                AssertPrices(tier.Prices, entry.Free, where + " tier");
            }

            var seenTiers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in entry.ServiceTiers ?? [])
            {
                var tierWhere = $"{where} service tier {row.Tier}";
                Assert.Contains(row.Tier, PricingServiceTiers.All);
                Assert.NotEqual(PricingServiceTiers.Default, row.Tier);
                Assert.True(seenTiers.Add(row.Tier), $"Duplicate service tier {tierWhere}");
                Assert.True(entry.IsVerified, $"Service tier rows need a verified entry {tierWhere}");
                if (row.IsVerified)
                {
                    Assert.NotEmpty(row.Prices);
                    Assert.True(row.Prices.ContainsKey(PricingUnits.Per1MInputTokens), tierWhere);
                    AssertPrices(row.Prices, entry.Free, tierWhere);
                }
                else
                {
                    Assert.Equal(PricingCatalogEntry.Unverified, row.Status);
                    Assert.Empty(row.Prices);
                    Assert.False(string.IsNullOrWhiteSpace(row.UnverifiedReason), $"Unverified tier row without reason {tierWhere}");
                }

                if (row.SourceUrl is not null) AssertHttps(row.SourceUrl);
            }

            foreach (var variant in entry.Variants ?? [])
            {
                Assert.False(string.IsNullOrWhiteSpace(variant.Name), where);
                AssertPrices(variant.Prices, entry.Free, where + " variant " + variant.Name);
            }
        }
    }

    [Fact]
    public void TheEmbeddedCatalogLoadsWithoutAliasCollisions()
    {
        var catalog = PricingCatalog.Embedded;
        Assert.Equal(Files.Count, catalog.Providers.Count);
        Assert.True(catalog.Providers.Sum(provider => provider.VerifiedCount) > 500);
    }

    [Fact]
    public void TheSchemaFileIsValidJsonAndListsEveryUnit()
    {
        var assembly = typeof(PricingCatalog).Assembly;
        var name = assembly.GetManifestResourceNames().Single(item => item.EndsWith("pricing-catalog.schema.json", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var document = JsonDocument.Parse(stream);
        var units = document.RootElement.GetProperty("$defs").GetProperty("prices").GetProperty("propertyNames")
            .GetProperty("enum").EnumerateArray().Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.True(units.SetEquals(PricingUnits.All));
    }

    [Fact]
    public void TheSchemaFileDescribesTheServiceTierRows()
    {
        var assembly = typeof(PricingCatalog).Assembly;
        var name = assembly.GetManifestResourceNames().Single(item => item.EndsWith("pricing-catalog.schema.json", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var document = JsonDocument.Parse(stream);
        var row = document.RootElement.GetProperty("$defs").GetProperty("entry").GetProperty("properties")
            .GetProperty("serviceTiers").GetProperty("items");
        var tiers = row.GetProperty("properties").GetProperty("tier").GetProperty("enum").EnumerateArray()
            .Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.True(tiers.SetEquals([PricingServiceTiers.Priority, PricingServiceTiers.Flex, PricingServiceTiers.Reserved]));
        // The entry itself still validates without the property: it is optional.
        Assert.DoesNotContain(
            "serviceTiers",
            document.RootElement.GetProperty("$defs").GetProperty("entry").GetProperty("required").EnumerateArray().Select(item => item.GetString()));
    }

    [Fact]
    public void TheBedrockCatalogCarriesVerifiedPriorityAndFlexRowsAndAnUnverifiedReservedRow()
    {
        var catalog = PricingCatalog.Embedded;
        var pro = catalog.Find("amazon-bedrock", "amazon.nova-pro-v1:0")!;
        Assert.Equal(1.4m, pro.ServiceTiers!.Single(row => row.Tier == "priority").Prices[PricingUnits.Per1MInputTokens]);
        Assert.False(pro.ServiceTiers!.Single(row => row.Tier == "reserved").IsVerified);

        var pricing = catalog.GetModelPricing("bedrock", "amazon.nova-pro-v1:0")!;
        Assert.Equal(0.8m, pricing.PricePer1MInput);
        Assert.Equal(5.6m, pricing.ForServiceTier("priority")!.PricePer1MOutput);
        Assert.Equal(0.4m, pricing.ForServiceTier("flex")!.PricePer1MInput);
        Assert.Null(pricing.ForServiceTier("reserved"));
    }

    private static void AssertPrices(IReadOnlyDictionary<string, decimal> prices, bool free, string where)
    {
        foreach (var (unit, price) in prices)
        {
            Assert.True(PricingUnits.All.Contains(unit), $"Unknown unit '{unit}' at {where}");
            Assert.True(price >= 0, $"Negative price at {where}");
            if (price == 0)
            {
                Assert.True(free || PricingUnits.ZeroAllowed.Contains(unit), $"Zero price {unit} at {where} needs free:true");
            }
        }
    }

    private static void AssertDate(string value)
        => Assert.True(
            DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            $"Invalid date '{value}'");

    private static void AssertHttps(string url)
    {
        Assert.True(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps,
            $"Not an https URL: {url}");
    }
}
