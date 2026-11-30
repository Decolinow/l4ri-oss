namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// A persisted, host-wide price override for one provider/model pair (administrator-managed, never tenant-writable).
/// Despite its historical name it is not limited to embeddings: <see cref="Kind"/> says which kind of model it prices
/// and <see cref="UnitPrices"/> carries every price dimension (keyed by the catalog's <c>PricingUnits</c>).
/// <para>
/// Compatibility: rows stored before the generalisation have only <see cref="PricePer1M"/> (the input price per 1M
/// tokens) and no <see cref="Kind"/>; they read as embedding overrides. <see cref="PricePer1M"/> always holds the input
/// price per 1M tokens (0 for a media model that has none), so old readers keep working.
/// </para>
/// </summary>
public sealed record EmbeddingPricingOverride(
    Guid Id,
    string Provider,
    string ModelName,
    decimal PricePer1M,
    string Currency,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    string? Kind = null,
    string? Note = null,
    IReadOnlyDictionary<string, decimal>? UnitPrices = null,
    IReadOnlyList<PricingOverrideTier>? Tiers = null);

/// <summary>Whole-request rates of an override that apply once the prompt reaches <see cref="MinimumPromptTokens"/>.</summary>
public sealed record PricingOverrideTier(long MinimumPromptTokens, IReadOnlyDictionary<string, decimal> Prices);
