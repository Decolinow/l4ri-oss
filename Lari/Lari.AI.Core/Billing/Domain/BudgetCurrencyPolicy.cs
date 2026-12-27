namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The currency a money budget can use. Usage cost is recorded in the currency of the pricing catalog, and a
/// budget only counts usage of its own currency, so a budget in any other currency would never accumulate or block.
/// </summary>
public static class BudgetCurrencyPolicy
{
    /// <summary>The currency of the pricing catalog, and so of every recorded cost.</summary>
    public const string CatalogCurrency = "USD";

    /// <summary>Whether a money budget in <paramref name="currency"/> counts usage.</summary>
    public static bool IsSupported(string? currency)
        => string.Equals(currency?.Trim(), CatalogCurrency, StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns a message when a money budget cannot use <paramref name="currency"/>; <c>null</c> when it can.</summary>
    public static string? Validate(string? currency)
        => IsSupported(currency)
            ? null
            : $"Money budgets support only {CatalogCurrency}, the currency of the pricing catalog and of the recorded cost; a budget in '{currency}' would never count any usage.";
}
