using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>Where a resolved model price came from.</summary>
public static class PricingSources
{
    /// <summary>The provider's own table: operator module configuration, live or seeded provider data.</summary>
    public const string Provider = "provider";

    /// <summary>The bundled public price catalog.</summary>
    public const string Catalog = "catalog";

    /// <summary>A host administrator's price override (the first layer: it beats every table).</summary>
    public const string Override = "override";
}

/// <summary>The price of one flat unit (an image, a second, 1K characters, ...) and where it comes from.</summary>
public sealed record UnitPriceResolution(decimal Price, string Currency, string Source);

/// <summary>Every unit price of a model (keyed by <c>PricingUnits</c>), its currency and where it comes from.</summary>
/// <param name="Variant">The name of the catalog variant the prices are those of (the request's variant matched one); <see langword="null"/> for the entry's own prices.</param>
public sealed record UnitPricesResolution(IReadOnlyDictionary<string, decimal> Prices, string Currency, string Source, string? Variant = null);

/// <summary>A resolved model price and the source that supplied it (<see cref="PricingSources"/>).</summary>
public sealed record PricingResolution(ModelPricing Pricing, string Source);

/// <summary>
/// The same lookup as <see cref="IPricingService"/>, with the source of the price. Read-only; admin screens use it to
/// show which price is effective for a model and where it comes from.
/// </summary>
public interface IPricingSourceService
{
    /// <summary>The price of a model and its source, or <c>null</c> when the price is unknown (never zero).</summary>
    Task<PricingResolution?> ResolveAsync(string provider, string modelId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The same lookup for many models of one provider, reading the provider's price table once. The result has one
    /// entry per requested model id (case-insensitive); a value is <c>null</c> when that price is unknown.
    /// </summary>
    Task<IReadOnlyDictionary<string, PricingResolution?>> ResolveManyAsync(
        string provider,
        IReadOnlyCollection<string> modelIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The price a model would have without any administrator override (provider table, then catalog), for one
    /// provider's models at once. Same shape as <see cref="ResolveManyAsync"/>.
    /// </summary>
    Task<IReadOnlyDictionary<string, PricingResolution?>> ResolveTablesAsync(
        string provider,
        IReadOnlyCollection<string> modelIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// A flat unit price (<c>PricingUnits</c>: per image, per second, per 1K characters, ...): an override first, then the
    /// verified catalog entry; <c>null</c> when unknown. Callers that price media consult this.
    /// </summary>
    Task<UnitPriceResolution?> ResolveUnitPriceAsync(
        string provider,
        string modelId,
        string unit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The whole unit price list of a model, the way media costing reads it: the administrator override when one matches
    /// (and only its prices: an override replaces the table price, so a unit it leaves out is not priced by the table),
    /// otherwise the verified catalog entry. <c>null</c> when the price is unknown (never an empty list); the default implementation
    /// returns <c>null</c>, so an implementer written before this member existed prices no media call.
    /// </summary>
    Task<UnitPricesResolution?> ResolveUnitPricesAsync(
        string provider,
        string modelId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<UnitPricesResolution?>(null);

    /// <summary>
    /// The unit prices of a request that asked for a pricing <paramref name="variant"/> (see <c>MediaVariants</c>): when the verified catalog entry has a
    /// variant that fits it, that variant's prices; otherwise the same as the overload without a variant. An administrator override has no variants and
    /// is returned as it is. The default implementation ignores the variant.
    /// </summary>
    Task<UnitPricesResolution?> ResolveUnitPricesAsync(
        string provider,
        string modelId,
        string? variant,
        CancellationToken cancellationToken = default)
        => ResolveUnitPricesAsync(provider, modelId, cancellationToken);
}

/// <summary>
/// Optional capability of a pricing service: the provider's own price table as the service holds it (cached for the cache window), so a caller
/// that lists every price does not download a live table again on each request.
/// </summary>
public interface IPricingTableSource
{
    /// <summary>
    /// The price table of <paramref name="provider"/> (exact provider name, case-insensitive), or <c>null</c> when no such provider is registered
    /// or its table cannot be read and none is cached. A table that was read earlier and is still inside the cache window is not read again.
    /// </summary>
    Task<IReadOnlyList<ModelPricing>?> GetProviderTableAsync(string provider, CancellationToken cancellationToken = default);
}
