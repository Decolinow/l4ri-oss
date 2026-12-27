using System.Globalization;
using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Catalog;

/// <summary>
/// Checks a provider file that did not ship with the package (an operator's external catalog) against the rules of the bundled files:
/// the header, the id and status of every entry, the units, and that a price is never negative, never zero by accident and never
/// present on an unverified entry.
/// </summary>
public static class PricingCatalogValidator
{
    /// <summary>Returns the problems of <paramref name="document"/>; an empty list means the file can be used.</summary>
    public static IReadOnlyList<string> Validate(PricingCatalogDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var problems = new List<string>();
        if (document.SchemaVersion != 1) problems.Add($"schemaVersion must be 1, not {document.SchemaVersion}.");
        if (string.IsNullOrWhiteSpace(document.Provider) || !IsSlug(document.Provider)) problems.Add("provider must be a lower-case slug.");
        foreach (var alias in document.Aliases ?? []) if (!IsSlug(alias)) problems.Add($"alias '{alias}' must be a lower-case slug.");
        if (!IsDate(document.AsOf)) problems.Add("asOf must be a date as yyyy-MM-dd.");
        if (string.IsNullOrWhiteSpace(document.Currency)) problems.Add("currency is required.");
        else if (BudgetCurrencyPolicy.Validate(document.Currency) is not null)
        {
            problems.Add($"currency '{document.Currency}' is not supported: price files must be in {BudgetCurrencyPolicy.CatalogCurrency}, the only currency a budget counts, and prices in another currency are refused.");
        }
        if (document.Entries is null || document.Entries.Count == 0)
        {
            problems.Add("the file has no entries.");
            return problems;
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(document.Entries.Select(entry => entry.Id ?? string.Empty), StringComparer.OrdinalIgnoreCase);
        foreach (var entry in document.Entries)
        {
            foreach (var alias in entry.Aliases ?? [])
            {
                if (string.IsNullOrWhiteSpace(alias)) problems.Add($"entry '{entry.Id}' has an empty alias.");
                else if (!names.Add(alias)) problems.Add($"entry '{entry.Id}' has the alias '{alias}', which another id or alias already uses.");
            }
        }

        foreach (var entry in document.Entries)
        {
            var where = $"entry '{entry.Id}'";
            if (string.IsNullOrWhiteSpace(entry.Id)) { problems.Add("an entry has no id."); continue; }
            if (!ids.Add(entry.Id)) problems.Add($"{where} is listed twice.");
            if (!PricingKinds.All.Contains(entry.Kind ?? string.Empty)) problems.Add($"{where} has the unknown kind '{entry.Kind}'.");
            if (!entry.IsVerified && !string.Equals(entry.Status, PricingCatalogEntry.Unverified, StringComparison.Ordinal))
            {
                problems.Add($"{where} has the unknown status '{entry.Status}'.");
            }

            var prices = entry.Prices ?? new Dictionary<string, decimal>();
            CheckPrices(prices, entry.Free, where, problems);
            if (entry.IsVerified)
            {
                if (prices.Count == 0) problems.Add($"{where} is verified but has no prices.");
                if (entry.Kind == PricingKinds.Chat && !entry.Free
                    && (!prices.ContainsKey(PricingUnits.Per1MInputTokens) || !prices.ContainsKey(PricingUnits.Per1MOutputTokens)))
                {
                    problems.Add($"{where} is a chat model without an input and an output price.");
                }
            }
            else if (prices.Count > 0)
            {
                problems.Add($"{where} is unverified and must not carry prices.");
            }

            foreach (var tier in entry.Tiers ?? [])
            {
                if (tier.MinimumPromptTokens <= 0) problems.Add($"{where} has a tier with a non-positive threshold.");
                CheckPrices(tier.Prices ?? new Dictionary<string, decimal>(), entry.Free, where + " tier", problems);
            }

            foreach (var next in entry.ScheduledPrices ?? [])
            {
                if (!IsDate(next.EffectiveFrom)) problems.Add($"{where} has a scheduled price with a bad effectiveFrom.");
                if (!entry.IsVerified || next.Prices is not { Count: > 0 }) problems.Add($"{where} has a scheduled price without verified prices.");
                CheckPrices(next.Prices ?? new Dictionary<string, decimal>(), entry.Free, where + " scheduled price", problems);
            }

            if (entry.AsOf is not null && !IsDate(entry.AsOf)) problems.Add($"{where} has a bad asOf.");
        }

        return problems;
    }

    private static void CheckPrices(IReadOnlyDictionary<string, decimal> prices, bool free, string where, List<string> problems)
    {
        foreach (var (unit, price) in prices)
        {
            if (!PricingUnits.All.Contains(unit)) problems.Add($"{where} uses the unknown unit '{unit}'.");
            else if (price < 0) problems.Add($"{where} has a negative price for {unit}.");
            else if (price == 0 && !free && !PricingUnits.ZeroAllowed.Contains(unit)) problems.Add($"{where} has a zero price for {unit} without free:true.");
        }
    }

    private static bool IsSlug(string value)
        => value.Length > 0 && char.IsAsciiLetterOrDigit(value[0]) && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    private static bool IsDate(string? value)
        => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
