namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The rolled days of a window as the usage report reads them: two views of the same rows, never added to each other.
/// </summary>
/// <param name="Totals">
/// What every total except the per-day ones is built from. A store may merge the days into one row per dimension tuple; a merged row
/// keeps calls with no price of a generation apart from the priced ones, and the newest agent name with the day that carried it.
/// </param>
/// <param name="Daily">What the per-day buckets are built from. A store may merge every dimension away and keep one row per day and kind.</param>
public sealed record UsageRollupMergedRows(IReadOnlyList<UsageRollupRow> Totals, IReadOnlyList<UsageRollupRow> Daily);
