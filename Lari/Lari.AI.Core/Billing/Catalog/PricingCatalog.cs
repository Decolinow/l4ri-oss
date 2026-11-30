using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Catalog;

/// <summary>
/// <see cref="IPricingCatalog"/> over a set of provider documents. <see cref="Embedded"/> loads the files shipped
/// inside this assembly (<c>Billing/Catalog/Data/*.json</c>).
/// </summary>
public sealed class PricingCatalog : IPricingCatalog
{
    private const string ResourceMarker = ".Billing.Catalog.Data.";
    private static readonly Lazy<PricingCatalog> EmbeddedCatalog = new(LoadEmbedded);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false
    };

    private readonly Dictionary<string, ProviderTable> _byProvider = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Builds the catalog from provider documents. Entries are resolved by provider name or alias and model id.
    /// </summary>
    public PricingCatalog(IEnumerable<PricingCatalogDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var providers = new List<PricingCatalogProviderInfo>();
        foreach (var document in documents.OrderBy(item => item.Provider, StringComparer.Ordinal))
        {
            var table = new ProviderTable(document);
            if (!_byProvider.TryAdd(document.Provider, table))
            {
                throw new ArgumentException($"Duplicate pricing catalog provider '{document.Provider}'.", nameof(documents));
            }

            foreach (var alias in document.Aliases ?? [])
            {
                if (!_byProvider.TryAdd(alias, table))
                {
                    throw new ArgumentException($"Pricing catalog alias '{alias}' is used twice.", nameof(documents));
                }
            }

            providers.Add(table.Info);
        }

        Providers = providers;
    }

    /// <summary>The catalog files embedded in this assembly, loaded once.</summary>
    public static PricingCatalog Embedded => EmbeddedCatalog.Value;

    /// <inheritdoc />
    public IReadOnlyList<PricingCatalogProviderInfo> Providers { get; }

    /// <summary>Parses one provider file. Throws <see cref="JsonException"/> when it is not valid catalog JSON.</summary>
    public static PricingCatalogDocument Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var document = JsonSerializer.Deserialize<PricingCatalogDocument>(json, JsonOptions)
            ?? throw new JsonException("The pricing catalog file is empty.");
        return document with
        {
            Entries = document.Entries?.Select(Normalize).ToArray() ?? []
        };
    }

    /// <summary>Reads every embedded provider file as (resource file name, document).</summary>
    public static IReadOnlyList<(string FileName, PricingCatalogDocument Document)> ReadEmbeddedDocuments()
    {
        var assembly = typeof(PricingCatalog).Assembly;
        var documents = new List<(string, PricingCatalogDocument)>();
        foreach (var name in assembly.GetManifestResourceNames()
                     .Where(item => item.Contains(ResourceMarker, StringComparison.Ordinal)
                         && item.EndsWith(".json", StringComparison.Ordinal))
                     .OrderBy(item => item, StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            var fileName = name[(name.IndexOf(ResourceMarker, StringComparison.Ordinal) + ResourceMarker.Length)..];
            documents.Add((fileName, Parse(reader.ReadToEnd())));
        }

        return documents;
    }

    /// <inheritdoc />
    public IReadOnlyList<PricingCatalogEntry> GetEntries(string provider)
        => !string.IsNullOrWhiteSpace(provider) && _byProvider.TryGetValue(provider.Trim(), out var table)
            ? table.Document.Entries
            : [];

    /// <inheritdoc />
    public PricingCatalogEntry? Find(string provider, string modelId)
        => string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(modelId)
            ? null
            : _byProvider.TryGetValue(provider.Trim(), out var table) && table.Entries.TryGetValue(modelId.Trim(), out var entry)
                ? entry
                : null;

    /// <inheritdoc />
    public ModelPricing? GetModelPricing(string provider, string modelId)
    {
        if (Find(provider, modelId) is not { IsVerified: true } entry) return null;
        var currency = _byProvider[provider.Trim()].Document.Currency;
        return ToModelPricing(entry, currency);
    }

    /// <inheritdoc />
    public decimal? GetUnitPrice(string provider, string modelId, string unit)
        => Find(provider, modelId) is { IsVerified: true } entry && entry.Prices.TryGetValue(unit, out var price)
            ? price
            : null;

    /// <inheritdoc />
    public PricingCatalogStatus GetStatus(DateOnly today, int staleAfterDays)
    {
        var providers = Providers
            .Select(item =>
            {
                var age = today.DayNumber - item.AsOf.DayNumber;
                return new PricingCatalogProviderStatus(
                    item.Provider, item.AsOf, age, age > staleAfterDays,
                    item.EntryCount, item.VerifiedCount, item.UnverifiedCount);
            })
            .ToArray();
        if (providers.Length == 0)
        {
            return new PricingCatalogStatus(today, today, 0, staleAfterDays, false, providers);
        }

        var oldest = providers.Min(item => item.AsOf);
        var newest = providers.Max(item => item.AsOf);
        var oldestAge = today.DayNumber - oldest.DayNumber;
        return new PricingCatalogStatus(newest, oldest, oldestAge, staleAfterDays, oldestAge > staleAfterDays, providers);
    }

    /// <summary>
    /// Converts a verified chat or embedding entry. Chat needs input and output rates; embeddings need an input rate.
    /// Returns null for any other kind or when a required rate is missing.
    /// </summary>
    public static ModelPricing? ToModelPricing(PricingCatalogEntry entry, string currency = "USD")
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.IsVerified) return null;
        var isChat = entry.Kind == PricingKinds.Chat;
        if (!isChat && entry.Kind != PricingKinds.Embedding) return null;
        if (!entry.Prices.TryGetValue(PricingUnits.Per1MInputTokens, out var input)) return null;
        decimal output = 0m;
        if (isChat && !entry.Prices.TryGetValue(PricingUnits.Per1MOutputTokens, out output)) return null;

        var tiers = entry.Tiers?
            .Where(tier => tier.Prices.ContainsKey(PricingUnits.Per1MInputTokens)
                && tier.Prices.ContainsKey(PricingUnits.Per1MOutputTokens))
            .OrderBy(tier => tier.MinimumPromptTokens)
            .Select(tier => new ModelPricingTier(
                tier.MinimumPromptTokens,
                tier.Prices[PricingUnits.Per1MInputTokens],
                tier.Prices[PricingUnits.Per1MOutputTokens],
                Optional(tier.Prices, PricingUnits.Per1MCacheReadTokens),
                Optional(tier.Prices, PricingUnits.Per1MCacheWriteTokens),
                Optional(tier.Prices, PricingUnits.Per1MCacheWrite1hTokens)))
            .ToArray();

        // A verified, non-default service tier row with its own input and output rates becomes a full price of its own.
        // A tier without such a row (unverified, absent) is simply missing: ModelPricing.ForServiceTier answers null for it.
        var serviceTiers = new Dictionary<string, ModelPricing>(StringComparer.Ordinal);
        foreach (var row in entry.ServiceTiers ?? [])
        {
            if (!row.IsVerified || row.Tier == PricingServiceTiers.Default
                || !row.Prices.TryGetValue(PricingUnits.Per1MInputTokens, out var tierInput))
            {
                continue;
            }

            decimal tierOutput = 0m;
            if (isChat && !row.Prices.TryGetValue(PricingUnits.Per1MOutputTokens, out tierOutput)) continue;
            serviceTiers[row.Tier] = new ModelPricing(
                entry.Id,
                tierInput,
                tierOutput,
                Optional(row.Prices, PricingUnits.Per1MCacheReadTokens),
                Optional(row.Prices, PricingUnits.Per1MCacheWriteTokens),
                currency,
                null,
                Optional(row.Prices, PricingUnits.Per1MCacheWrite1hTokens));
        }

        return new ModelPricing(
            entry.Id,
            input,
            output,
            Optional(entry.Prices, PricingUnits.Per1MCacheReadTokens),
            Optional(entry.Prices, PricingUnits.Per1MCacheWriteTokens),
            currency,
            tiers is { Length: > 0 } ? tiers : null,
            Optional(entry.Prices, PricingUnits.Per1MCacheWrite1hTokens),
            serviceTiers.Count > 0 ? serviceTiers : null);
    }

    /// <summary>
    /// A flat per-unit generation price for a verified entry (image, second, 1K characters, ...), or null when the
    /// entry has no price in that unit.
    /// </summary>
    public static GenerationPricing? ToGenerationPricing(PricingCatalogEntry? entry, string unit, string operation, string currency = "USD")
        => entry is { IsVerified: true } && entry.Prices.TryGetValue(unit, out var price)
            ? new GenerationPricing(operation, price, currency)
            : null;

    private static decimal? Optional(IReadOnlyDictionary<string, decimal> prices, string unit)
        => prices.TryGetValue(unit, out var price) ? price : null;

    private static PricingCatalogEntry Normalize(PricingCatalogEntry entry)
        => entry with
        {
            Prices = entry.Prices ?? new Dictionary<string, decimal>(),
            Tiers = entry.Tiers?.Select(tier => tier with { Prices = tier.Prices ?? new Dictionary<string, decimal>() }).ToArray(),
            Variants = entry.Variants?.Select(variant => variant with { Prices = variant.Prices ?? new Dictionary<string, decimal>() }).ToArray(),
            ServiceTiers = entry.ServiceTiers?
                .Select(row => row with { Tier = PricingServiceTiers.Normalize(row.Tier), Prices = row.Prices ?? new Dictionary<string, decimal>() })
                .ToArray()
        };

    private static PricingCatalog LoadEmbedded()
        => new(ReadEmbeddedDocuments().Select(item => item.Document));

    private sealed class ProviderTable
    {
        public ProviderTable(PricingCatalogDocument document)
        {
            Document = document;
            Entries = new Dictionary<string, PricingCatalogEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in document.Entries)
            {
                // A duplicate id is a catalog defect (the schema tests reject it); the first entry wins at runtime.
                Entries.TryAdd(entry.Id, entry);
            }

            var verified = document.Entries.Count(entry => entry.IsVerified);
            Info = new PricingCatalogProviderInfo(
                document.Provider,
                document.Aliases ?? [],
                DateOnly.ParseExact(document.AsOf, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                document.Currency,
                document.Sources,
                document.Entries.Count,
                verified,
                document.Entries.Count - verified);
        }

        public PricingCatalogDocument Document { get; }
        public Dictionary<string, PricingCatalogEntry> Entries { get; }
        public PricingCatalogProviderInfo Info { get; }
    }
}
