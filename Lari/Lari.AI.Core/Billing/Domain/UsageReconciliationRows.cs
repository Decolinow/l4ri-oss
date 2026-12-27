namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The ledger rows of one run tree, purpose and currency added together, the input of the usage reconciliation.
/// </summary>
/// <param name="RunKey">The root run id of the rows, else their run id (trimmed); "" for rows of no run.</param>
/// <param name="Purpose">Why the calls ran.</param>
/// <param name="Currency">The currency of the cost; USD when the row names none.</param>
/// <param name="Cost">The sum of the cost of the priced rows.</param>
/// <param name="Calls">Number of ledger rows.</param>
/// <param name="UnpricedCalls">Rows with no stored cost.</param>
public sealed record UsageReconciliationRow(
    string RunKey,
    EmbeddingUsagePurpose Purpose,
    string Currency,
    decimal Cost,
    long Calls,
    long UnpricedCalls);

/// <summary>The reconciliation rows of one window.</summary>
/// <param name="Rows">One entry per run tree, purpose and currency.</param>
/// <param name="Truncated">True when a store without in-database aggregation stopped at its row cap.</param>
public sealed record UsageReconciliationAggregate(IReadOnlyList<UsageReconciliationRow> Rows, bool Truncated);

/// <summary>The rule of the reconciliation grouping in plain C#: the default of the store port and the oracle of the store queries.</summary>
public static class UsageReconciliationFold
{
    /// <summary>The run tree of a row: its root run, else its run, else "".</summary>
    public static string RunKeyOf(EmbeddingUsageRecord row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var root = UsageRollupFold.Normalize(row.RootRunId);
        return root.Length > 0 ? root : UsageRollupFold.Normalize(row.RunId);
    }

    /// <summary>Groups ledger rows by run tree, purpose and currency.</summary>
    public static IReadOnlyList<UsageReconciliationRow> FromLedger(IEnumerable<EmbeddingUsageRecord> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return Ordered(rows
            .GroupBy(row => (RunKey: RunKeyOf(row), row.Purpose, Currency: CurrencyOf(row.Currency)))
            .Select(group => new UsageReconciliationRow(
                group.Key.RunKey, group.Key.Purpose, group.Key.Currency, group.Sum(row => row.Cost ?? 0m), group.LongCount(),
                group.LongCount(row => row.Cost is null))));
    }

    /// <summary>Orders rows by their key, so two results can be compared.</summary>
    public static IReadOnlyList<UsageReconciliationRow> Ordered(IEnumerable<UsageReconciliationRow> rows)
        => rows
            .OrderBy(row => row.RunKey, StringComparer.Ordinal)
            .ThenBy(row => row.Purpose)
            .ThenBy(row => row.Currency, StringComparer.Ordinal)
            .ToArray();

    private static string CurrencyOf(string? currency)
    {
        var normalized = UsageRollupFold.Normalize(currency);
        return normalized.Length == 0 ? UsageRollupRow.DefaultCurrency : normalized;
    }
}
