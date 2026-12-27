namespace Lari.AI.Core.Billing.Ports;

/// <summary>How a repricing request ended.</summary>
public enum UsageRepriceOutcome
{
    /// <summary>The rows were priced again (or, for a dry run, counted).</summary>
    Done = 0,

    /// <summary>The interval is longer than <see cref="IUsageRepricingService.MaxDays"/> days or inverted.</summary>
    IntervalTooLong = 1,

    /// <summary>The interval starts before the days whose raw rows the retention deleted.</summary>
    BeforeRawPurge = 2,

    /// <summary>There is no usage ledger store to rewrite.</summary>
    NoStore = 3
}

/// <param name="Rows">Ledger rows of the interval that were looked at.</param>
/// <param name="Changed">Rows whose cost or currency changes (or changed).</param>
/// <param name="Skipped">Rows left as they were: no price exists now (the action never removes a recorded cost), or the purpose is not repriced.</param>
/// <param name="Unavailable">Rows of calls that reported no usage: nothing to price.</param>
/// <param name="CostBefore">Sum of the recorded costs of the changed token rows (a dry run reports it too), in the currency of each row; use <see cref="ByModel"/> to read it per currency.</param>
/// <param name="CostAfter">Sum of the new costs of the same rows.</param>
/// <param name="GenerationPriced">Image, video and speech rows that had no price and got one now, from the measures their row kept.</param>
/// <param name="ByModel">The money difference per provider, model and currency of the changed token rows.</param>
/// <param name="DaysMarked">UTC days of the changed rows, marked dirty for the rollups unless it was a dry run. The same days are deleted from the Parquet export state (<see cref="IUsageExportStateStore.InvalidateDaysAsync"/>) unless it was a dry run, so the export writes them again.</param>
public sealed record UsageRepriceResult(
    UsageRepriceOutcome Outcome,
    long Rows,
    long Changed,
    long Skipped,
    long Unavailable,
    int DaysMarked,
    bool DryRun,
    string? Message = null,
    decimal CostBefore = 0m,
    decimal CostAfter = 0m,
    long GenerationPriced = 0,
    IReadOnlyList<UsageRepriceModelDelta>? ByModel = null);

/// <summary>The money difference of a repricing for one model and currency: the recorded cost of the changed rows and their cost at the prices of their day.</summary>
public sealed record UsageRepriceModelDelta(string Provider, string Model, string Currency, long Rows, decimal CostBefore, decimal CostAfter);

/// <summary>
/// The administrator's repricing action: it prices the token rows of the usage ledger in an interval again with the prices in force now
/// and rewrites <c>Cost</c>, <c>Currency</c> and <c>RepricedAt</c> of the rows that changed, in place. Generation rows are not repriced: they
/// stay as charged. A row with no price now keeps its recorded cost. The days of the changed rows are marked dirty for the rollups (and deleted from the export state, so the Parquet export writes them again), so
/// the report and the budgets read them from the raw rows until the job rebuilds them, and an audit entry records who, when, the
/// interval and the counts.
/// </summary>
public interface IUsageRepricingService
{
    /// <summary>The longest interval, in days, one repricing may cover.</summary>
    public const int MaxDays = 92;

    /// <summary>
    /// Reprices the stored usage of the tenant (optionally one user) between the two days. With <paramref name="dryRun"/> it only reports what would change.
    /// </summary>
    ValueTask<UsageRepriceResult> RepriceAsync(
        string tenantId, string? userId, DateOnly since, DateOnly until, bool dryRun, CancellationToken cancellationToken = default);
}
