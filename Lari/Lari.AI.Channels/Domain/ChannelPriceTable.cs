namespace Lari.AI.Channels.Domain;

/// <summary>Billing categories of an outbound channel message, as the provider reports them.</summary>
public static class ChannelPricingCategories
{
    /// <summary>A free-form reply inside the service window.</summary>
    public const string Service = "service";
    /// <summary>A utility template.</summary>
    public const string Utility = "utility";
    /// <summary>An authentication template.</summary>
    public const string Authentication = "authentication";
    /// <summary>A marketing template.</summary>
    public const string Marketing = "marketing";
}

/// <summary>Editable price per delivered message, by category, in one currency.</summary>
public sealed record ChannelPriceTable(string Currency, IReadOnlyDictionary<string, decimal> Prices)
{
    /// <summary>
    /// Starting values in BRL. They are estimates, not Meta's BRL price list, and must be checked against it
    /// before a real account is connected.
    /// </summary>
    public static ChannelPriceTable EstimatedBrl { get; } = new(
        "BRL",
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            [ChannelPricingCategories.Service] = 0.04m,
            [ChannelPricingCategories.Utility] = 0.04m,
            [ChannelPricingCategories.Authentication] = 0.04m,
            [ChannelPricingCategories.Marketing] = 0.35m,
        });

    /// <summary>The price of a category; an unknown category costs as much as the most expensive one.</summary>
    public decimal PriceOf(string category)
        => Prices.TryGetValue(category, out var price) ? price : Prices.Values.DefaultIfEmpty(0m).Max();
}
