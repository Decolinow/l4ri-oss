namespace Lari.AI.Core.Billing.Catalog;

/// <summary>
/// The one rule for "these two provider names are the same provider" when a price override is matched to a call: equal names (trimmed,
/// case-insensitive), or the same catalog entry (a catalog key or one of its aliases). Used by every price resolver, so an override saved
/// under an alias applies to chat, media and embedding calls alike.
/// </summary>
public static class PricingProviderMatch
{
    /// <summary>
    /// Whether the two provider names refer to the same provider, comparing aliases known to <paramref name="catalog"/>; without a catalog only equal names (ignoring case) match.
    /// </summary>
    public static bool Same(IPricingCatalog? catalog, string left, string right)
    {
        if (left.Trim().Equals(right.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return catalog is not null
            && CatalogKey(catalog, left) is { } leftKey
            && CatalogKey(catalog, right) is { } rightKey
            && leftKey.Equals(rightKey, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The catalog key of a provider named by its key or an alias, or <c>null</c> when the catalog does not know it.</summary>
    public static string? CatalogKey(IPricingCatalog catalog, string provider)
    {
        var name = provider.Trim();
        return catalog.Providers
            .FirstOrDefault(info => info.Provider.Equals(name, StringComparison.OrdinalIgnoreCase)
                || info.Aliases.Contains(name, StringComparer.OrdinalIgnoreCase))?.Provider;
    }
}
