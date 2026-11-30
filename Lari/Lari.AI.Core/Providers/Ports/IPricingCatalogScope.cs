namespace Lari.AI.Core.Providers.Ports;

/// <summary>
/// Optional capability of an <see cref="IPricingProvider"/> whose prices depend on a region or location. The bundled
/// price catalog holds one baseline rate per model (the provider's home region or global endpoint). A provider scoped
/// to another region returns <c>false</c> so that baseline is never applied to it: a price that cannot be verified for
/// that region stays unknown instead of being inferred from another one.
/// </summary>
public interface IPricingCatalogScope
{
    /// <summary>True when the bundled catalog rates are valid for the provider's configured region.</summary>
    bool CatalogPricesApply { get; }
}
