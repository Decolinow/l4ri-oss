using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Catalog;

/// <summary>
/// The bundled catalog of public list prices (one file per provider, each with an <c>asOf</c> date). It is the default
/// price source when no operator override and no live provider price exists. A model that is not in the catalog, or
/// whose entry is <c>unverified</c>, resolves as <c>null</c>: an unknown price is never reported as zero.
/// </summary>
public interface IPricingCatalog
{
    /// <summary>The provider files of the catalog, ordered by provider key.</summary>
    IReadOnlyList<PricingCatalogProviderInfo> Providers { get; }

    /// <summary>Every entry of a provider file (key or alias), ordered by id; empty for an unknown provider.</summary>
    IReadOnlyList<PricingCatalogEntry> GetEntries(string provider);

    /// <summary>
    /// Finds the entry for a provider (a provider key or one of its aliases, case-insensitive) and an exact model id
    /// (case-insensitive). Returns unverified entries too; use <see cref="PricingCatalogEntry.IsVerified"/>.
    /// </summary>
    PricingCatalogEntry? Find(string provider, string modelId);

    /// <summary>
    /// The token price of a verified <c>chat</c> or <c>embedding</c> entry in the shape the cost calculator uses, or
    /// <c>null</c> when the entry is missing, unverified or not token priced.
    /// </summary>
    ModelPricing? GetModelPricing(string provider, string modelId);

    /// <summary>The price of one unit (<see cref="PricingUnits"/>) of a verified entry, or <c>null</c> when unknown.</summary>
    decimal? GetUnitPrice(string provider, string modelId, string unit);

    /// <summary>Summarizes how old the bundled prices are.</summary>
    PricingCatalogStatus GetStatus(DateOnly today, int staleAfterDays);
}

/// <summary>Identity and freshness of one provider file.</summary>
public sealed record PricingCatalogProviderInfo(
    string Provider,
    IReadOnlyList<string> Aliases,
    DateOnly AsOf,
    string Currency,
    IReadOnlyList<string> Sources,
    int EntryCount,
    int VerifiedCount,
    int UnverifiedCount);

/// <summary>How old the bundled catalog is, for operators and the admin UI.</summary>
public sealed record PricingCatalogStatus(
    DateOnly NewestAsOf,
    DateOnly OldestAsOf,
    int OldestAgeDays,
    int StaleAfterDays,
    bool IsStale,
    IReadOnlyList<PricingCatalogProviderStatus> Providers);

/// <summary>Freshness of one provider file.</summary>
public sealed record PricingCatalogProviderStatus(
    string Provider,
    DateOnly AsOf,
    int AgeDays,
    bool IsStale,
    int EntryCount,
    int VerifiedCount,
    int UnverifiedCount);
