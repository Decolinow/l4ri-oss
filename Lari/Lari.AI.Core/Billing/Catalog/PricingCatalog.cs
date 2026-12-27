using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Catalog;

/// <summary>The catalog that results from adding an external catalog to the bundled one, and what was done with each file.</summary>
/// <param name="Catalog">The merged catalog; the bundled one when no file was used.</param>
/// <param name="AppliedFiles">How many external files replaced or extended a provider.</param>
/// <param name="Notes">One line per file: used, or why it was left out.</param>
public sealed record PricingCatalogOverlay(PricingCatalog Catalog, int AppliedFiles, IReadOnlyList<string> Notes);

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

    private readonly TimeProvider _time;
    private readonly Dictionary<string, ProviderTable> _byProvider = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Builds the catalog from provider documents. Entries are resolved by provider name or alias and model id.
    /// An entry's <see cref="PricingCatalogEntry.ScheduledPrices"/> take over on their day, read from <paramref name="timeProvider"/> (UTC).
    /// </summary>
    public PricingCatalog(IEnumerable<PricingCatalogDocument> documents, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(documents);
        _time = timeProvider ?? TimeProvider.System;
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
        Documents = _byProvider.Values.Select(table => table.Document).Distinct().OrderBy(item => item.Provider, StringComparer.Ordinal).ToArray();
    }

    /// <summary>The provider documents this catalog was built from, one per provider.</summary>
    public IReadOnlyList<PricingCatalogDocument> Documents { get; }

    /// <summary>
    /// Builds a catalog from this one and the provider files of an operator's external catalog: a valid file for a provider replaces the
    /// bundled one when its <c>asOf</c> is later, a valid file for a provider the package does not know is added, and every other file
    /// (invalid, older or the same date, clashing with another provider's name or alias) is left out with the reason in
    /// <see cref="PricingCatalogOverlay.Notes"/>. The bundled catalog is never changed.
    /// </summary>
    public PricingCatalogOverlay WithExternal(IEnumerable<(string Source, PricingCatalogDocument Document)> external)
    {
        ArgumentNullException.ThrowIfNull(external);
        var documents = Documents.ToDictionary(item => item.Provider, StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        var applied = 0;
        foreach (var (source, document) in external)
        {
            var problems = PricingCatalogValidator.Validate(document);
            if (problems.Count > 0)
            {
                notes.Add($"{source}: not used, {problems[0]}{(problems.Count > 1 ? $" (and {problems.Count - 1} more)" : string.Empty)}");
                continue;
            }

            if (documents.TryGetValue(document.Provider, out var current)
                && string.CompareOrdinal(document.AsOf, current.AsOf) <= 0)
            {
                notes.Add($"{source}: not used, its asOf {document.AsOf} is not later than the {current.AsOf} of the catalog in use for '{document.Provider}'.");
                continue;
            }

            var trial = new Dictionary<string, PricingCatalogDocument>(documents, StringComparer.OrdinalIgnoreCase) { [document.Provider] = document };
            try
            {
                _ = new PricingCatalog(trial.Values, _time);
            }
            catch (ArgumentException exception)
            {
                notes.Add($"{source}: not used, {exception.Message}");
                continue;
            }

            documents = trial;
            applied++;
            notes.Add($"{source}: '{document.Provider}' as of {document.AsOf} replaces or extends the bundled prices.");
        }

        return new PricingCatalogOverlay(applied == 0 ? this : new PricingCatalog(documents.Values, _time), applied, notes);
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
            ? table.Document.Entries.Select(InForce).ToArray()
            : [];

    /// <inheritdoc />
    /// <remarks>
    /// An exact id wins, then an exact alias of an entry. Otherwise the id is tried without its date suffix (<c>-20251001</c>, <c>-2025-10-01</c>, <c>@20251001</c>),
    /// without a geographic inference-profile prefix (<c>us.</c>, <c>eu.</c>, ...), and without both, so a dated or regional
    /// variant of a catalogued model resolves to the price of its base entry; those variants are looked up as ids first, then as
    /// aliases. An unknown id stays unknown.
    /// </remarks>
    public PricingCatalogEntry? Find(string provider, string modelId)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(modelId)
            || !_byProvider.TryGetValue(provider.Trim(), out var table))
        {
            return null;
        }

        var id = modelId.Trim();
        if (table.Entries.TryGetValue(id, out var exact) || table.Aliases.TryGetValue(id, out exact))
        {
            return InForce(exact);
        }

        var withoutDate = PricingModelKeys.WithoutDateSuffix(id);
        var withoutRegion = PricingModelKeys.WithoutGeographicPrefix(id);
        var withoutBoth = withoutRegion is null ? null : PricingModelKeys.WithoutDateSuffix(withoutRegion);
        foreach (var lookup in new[] { table.Entries, table.Aliases })
        {
            foreach (var candidate in new[] { withoutDate, withoutRegion, withoutBoth })
            {
                if (candidate is not null && lookup.TryGetValue(candidate, out var entry))
                {
                    return InForce(entry);
                }
            }
        }

        return null;
    }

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

        // A verified "batch" variant is the price of a call sent through the provider's batch processing: it answers the batch service tier,
        // unless the entry has a service-tier row of its own with that name.
        if (!serviceTiers.ContainsKey(PricingServiceTiers.Batch)
            && entry.Variants?.FirstOrDefault(variant => string.Equals(variant.Name, PricingServiceTiers.Batch, StringComparison.OrdinalIgnoreCase)) is { } batch
            && batch.Prices.TryGetValue(PricingUnits.Per1MInputTokens, out var batchInput))
        {
            decimal batchOutput = 0m;
            if (!isChat || batch.Prices.TryGetValue(PricingUnits.Per1MOutputTokens, out batchOutput))
            {
                serviceTiers[PricingServiceTiers.Batch] = new ModelPricing(
                    entry.Id,
                    batchInput,
                    batchOutput,
                    Optional(batch.Prices, PricingUnits.Per1MCacheReadTokens),
                    Optional(batch.Prices, PricingUnits.Per1MCacheWriteTokens),
                    currency,
                    null,
                    Optional(batch.Prices, PricingUnits.Per1MCacheWrite1hTokens));
            }
        }

        var earlier = new List<ModelPricing>();
        foreach (var version in entry.PriceHistory ?? [])
        {
            if (!DateOnly.TryParseExact(version.EffectiveFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
                || !version.Prices.TryGetValue(PricingUnits.Per1MInputTokens, out var oldInput))
            {
                continue;
            }

            decimal oldOutput = 0m;
            if (isChat && !version.Prices.TryGetValue(PricingUnits.Per1MOutputTokens, out oldOutput)) continue;
            earlier.Add(new ModelPricing(
                entry.Id,
                oldInput,
                oldOutput,
                Optional(version.Prices, PricingUnits.Per1MCacheReadTokens),
                Optional(version.Prices, PricingUnits.Per1MCacheWriteTokens),
                currency,
                null,
                Optional(version.Prices, PricingUnits.Per1MCacheWrite1hTokens),
                null,
                from));
        }

        DateOnly? effectiveFrom = DateOnly.TryParseExact(entry.EffectiveFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var current)
            ? current
            : null;
        return new ModelPricing(
            entry.Id,
            input,
            output,
            Optional(entry.Prices, PricingUnits.Per1MCacheReadTokens),
            Optional(entry.Prices, PricingUnits.Per1MCacheWriteTokens),
            currency,
            tiers is { Length: > 0 } ? tiers : null,
            Optional(entry.Prices, PricingUnits.Per1MCacheWrite1hTokens),
            serviceTiers.Count > 0 ? serviceTiers : null,
            effectiveFrom,
            earlier.Count > 0 ? earlier : null);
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

    /// <summary>The entry as it is priced today: each scheduled price whose day has come replaces the prices, which move to the history.</summary>
    private PricingCatalogEntry InForce(PricingCatalogEntry entry)
    {
        if (entry.ScheduledPrices is not { Count: > 0 } scheduled) return entry;
        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var next in scheduled.OrderBy(item => item.EffectiveFrom, StringComparer.Ordinal))
        {
            // ISO dates order as text.
            if (string.CompareOrdinal(next.EffectiveFrom, today) > 0) break;
            var replaced = new PricingCatalogPriceVersion(entry.EffectiveFrom ?? "0001-01-01", entry.Prices);
            entry = entry with
            {
                Prices = next.Prices,
                Variants = next.Variants ?? entry.Variants,
                EffectiveFrom = next.EffectiveFrom,
                PriceHistory = [.. entry.PriceHistory ?? [], replaced]
            };
        }

        return entry;
    }

    private static PricingCatalogEntry Normalize(PricingCatalogEntry entry)
        => entry with
        {
            Prices = entry.Prices ?? new Dictionary<string, decimal>(),
            Tiers = entry.Tiers?.Select(tier => tier with { Prices = tier.Prices ?? new Dictionary<string, decimal>() }).ToArray(),
            Variants = entry.Variants?.Select(variant => variant with { Prices = variant.Prices ?? new Dictionary<string, decimal>() }).ToArray(),
            ServiceTiers = entry.ServiceTiers?
                .Select(row => row with { Tier = PricingServiceTiers.Normalize(row.Tier), Prices = row.Prices ?? new Dictionary<string, decimal>() })
                .ToArray(),
            PriceHistory = entry.PriceHistory?
                .Select(version => version with { Prices = version.Prices ?? new Dictionary<string, decimal>() })
                .ToArray(),
            ScheduledPrices = entry.ScheduledPrices?
                .Select(next => next with
                {
                    Prices = next.Prices ?? new Dictionary<string, decimal>(),
                    Variants = next.Variants?.Select(variant => variant with { Prices = variant.Prices ?? new Dictionary<string, decimal>() }).ToArray()
                })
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
                foreach (var alias in entry.Aliases ?? []) Aliases.TryAdd(alias, entry);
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
        public Dictionary<string, PricingCatalogEntry> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);
        public PricingCatalogProviderInfo Info { get; }
    }
}
