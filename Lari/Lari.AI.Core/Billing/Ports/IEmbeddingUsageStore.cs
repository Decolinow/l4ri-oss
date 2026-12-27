using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// Durable store for <see cref="EmbeddingUsageRecord"/> entries. Queries are tenant-scoped and optionally narrowed by user/agent and a
/// time window, matching the shapes the budget and analytics services need.
/// </summary>
public interface IEmbeddingUsageStore
{
    /// <summary>Appends a record to the ledger.</summary>
    ValueTask RecordAsync(
        EmbeddingUsageRecord record,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the records of the tenant, up to <paramref name="limit"/> rows, optionally filtered by user, agent and time range.
    /// </summary>
    ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
        string tenantId,
        string? userId = null,
        string? agentId = null,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        int limit = 5000,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The priced cost of each of <paramref name="runIds"/> (run id in the <c>RunId</c> string format of the rows, a guid in its default form),
    /// one entry per run and currency, computed by the store in one grouped query (the run history page asks for its runs at once). A run with
    /// no priced row is absent. Only rows whose timestamp is inside <paramref name="since"/> to <paramref name="until"/> (both inclusive) are
    /// read, which is what the existing tenant and time index serves: the caller passes the window that holds the runs (their creation and end
    /// times), so no index is added to the hot write path of the ledger. Another tenant's rows are never read. A default interface member that
    /// knows no cost: the first-party stores override it, and a store that does not simply leaves the cost column of the run history empty.
    /// </summary>
    ValueTask<IReadOnlyList<RunCostSummary>> SumCostByRunAsync(
        string tenantId,
        IReadOnlyCollection<string> runIds,
        DateTimeOffset since,
        DateTimeOffset until,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<RunCostSummary>>([]);

    /// <summary>
    /// Lists the rows of the tenant that carry <paramref name="brandId"/> (<see cref="EmbeddingUsageRecord.BrandId"/>), oldest first,
    /// up to <paramref name="limit"/> rows, inside the inclusive <paramref name="since"/> and <paramref name="until"/> window. Rows
    /// without a brand never match. The durable first-party stores filter in the query and compare the id as written; the in-memory
    /// store and the default member ignore case. The default reads the window through <see cref="ListPageAsync"/> and filters in
    /// memory, so a host store that does not override it keeps working.
    /// </summary>
    async ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListByBrandAsync(
        string tenantId,
        string brandId,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        int limit = 5000,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(brandId);
        var matches = new List<EmbeddingUsageRecord>();
        await foreach (var row in ReadWindowAsync(tenantId, since, until?.AddTicks(1), cancellationToken))
        {
            if (!string.Equals(row.BrandId, brandId, StringComparison.OrdinalIgnoreCase)) continue;
            matches.Add(row);
            if (matches.Count >= limit) break;
        }

        return matches;
    }

    /// <summary>The most rows the default <see cref="ListPageAsync"/> reads from <see cref="ListAsync"/>.</summary>
    public const int FallbackReadLimit = 5000;

    /// <summary>
    /// Returns up to <paramref name="pageSize"/> rows of the tenant strictly after <paramref name="after"/> in the total order
    /// <c>(Timestamp ascending, Id ascending)</c>, inside the inclusive <paramref name="since"/> and <paramref name="until"/> window.
    /// First-party stores override this with an indexed keyset query. The default implementation lets a host store that
    /// only implements <see cref="ListAsync"/> keep working: it reads at most <see cref="FallbackReadLimit"/> rows (the
    /// oldest ones) and pages over them in memory, so it is neither tie-safe against concurrent writes nor able to see
    /// rows beyond that cap.
    /// </summary>
    async ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListPageAsync(
        string tenantId,
        DateTimeOffset? since,
        DateTimeOffset? until,
        UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var rows = await ListAsync(tenantId, null, null, since, until, FallbackReadLimit, cancellationToken);
        return rows
            .Where(row => after is null
                || row.Timestamp > after.Timestamp
                || (row.Timestamp == after.Timestamp && row.Id.CompareTo(after.Id) > 0))
            .OrderBy(row => row.Timestamp)
            .ThenBy(row => row.Id)
            .Take(pageSize)
            .ToArray();
    }

    /// <summary>The page size of the default members that read the ledger through <see cref="ListPageAsync"/>.</summary>
    public const int FallbackPageSize = 1000;

    /// <summary>
    /// The rollup rows (<see cref="UsageRollupKind.Ledger"/>) of the tenant's rows inside the window, one per UTC day and dimension
    /// tuple, computed by the store itself (a <c>$group</c> in MongoDB, a <c>GROUP BY</c> in PostgreSQL): no row travels to the
    /// application. <paramref name="since"/> is inclusive and <paramref name="untilExclusive"/> exclusive. The rules are those of
    /// <see cref="UsageRollupFold"/>, and the default implementation is that fold over <see cref="ListPageAsync"/>: it reads at
    /// most <paramref name="maxRows"/> rows and then sets <see cref="UsageAggregateResult.Truncated"/>, so a host store that
    /// only pages keeps working.
    /// </summary>
    async ValueTask<UsageAggregateResult> AggregateAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        long maxRows = 5_000_000,
        CancellationToken cancellationToken = default)
    {
        var accumulator = new UsageRollupFold.Accumulator();
        var truncated = false;
        await foreach (var row in ReadWindowAsync(tenantId, since, untilExclusive, cancellationToken))
        {
            if (accumulator.SourceRows >= maxRows)
            {
                truncated = true;
                break;
            }

            accumulator.Add(row);
        }

        return new UsageAggregateResult(accumulator.ToRows(), truncated);
    }

    /// <summary>
    /// Budget sums: per user, agent and currency, the rows of every purpose except <see cref="EmbeddingUsagePurpose.GenerationUnpriced"/>
    /// (<see cref="UsageLedgerTotal.Tokens"/> is the sum of <c>Tokens</c>), with no row limit. Both bounds are optional;
    /// <paramref name="untilExclusive"/> is exclusive. The default folds over <see cref="ListPageAsync"/>.
    /// </summary>
    async ValueTask<IReadOnlyList<UsageLedgerTotal>> SumAsync(
        string tenantId,
        DateTimeOffset? since = null,
        DateTimeOffset? untilExclusive = null,
        CancellationToken cancellationToken = default)
    {
        var rows = new List<EmbeddingUsageRecord>();
        await foreach (var row in ReadWindowAsync(tenantId, since, untilExclusive, cancellationToken)) rows.Add(row);
        return UsageRollupFold.SumLedger(rows);
    }

    /// <summary>
    /// The spend of one brand: the <see cref="SumAsync"/> totals (per user, agent and currency, without
    /// <see cref="EmbeddingUsagePurpose.GenerationUnpriced"/>, no row limit) of only the rows that carry <paramref name="brandId"/>,
    /// matched as <see cref="ListByBrandAsync"/> of the same store matches it. Both bounds are optional; <paramref name="since"/> is
    /// inclusive and <paramref name="untilExclusive"/> exclusive. The first-party stores group in the database; the default folds over
    /// <see cref="ListPageAsync"/>.
    /// </summary>
    async ValueTask<IReadOnlyList<UsageLedgerTotal>> SumByBrandAsync(
        string tenantId,
        string brandId,
        DateTimeOffset? since = null,
        DateTimeOffset? untilExclusive = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(brandId);
        var rows = new List<EmbeddingUsageRecord>();
        await foreach (var row in ReadWindowAsync(tenantId, since, untilExclusive, cancellationToken))
        {
            if (string.Equals(row.BrandId, brandId, StringComparison.OrdinalIgnoreCase)) rows.Add(row);
        }

        return UsageRollupFold.SumLedger(rows);
    }

    /// <summary>
    /// The tenant's rows of the window grouped by run tree (root run, else run), purpose and currency, for the usage reconciliation.
    /// <paramref name="since"/> is inclusive and <paramref name="untilExclusive"/> exclusive. The first-party durable stores group in the
    /// database; the default is <see cref="UsageReconciliationFold"/> over at most <paramref name="maxRows"/> rows of <see cref="ListPageAsync"/>.
    /// </summary>
    async ValueTask<UsageReconciliationAggregate> AggregateForReconciliationAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        long maxRows = 5_000_000,
        CancellationToken cancellationToken = default)
    {
        var rows = new List<EmbeddingUsageRecord>();
        var truncated = false;
        await foreach (var row in ReadWindowAsync(tenantId, since, untilExclusive, cancellationToken))
        {
            if (rows.Count >= maxRows)
            {
                truncated = true;
                break;
            }

            rows.Add(row);
        }

        return new UsageReconciliationAggregate(UsageReconciliationFold.FromLedger(rows), truncated);
    }

    /// <summary>How many rows the tenant has per UTC day inside the window (oldest day first). The default folds over <see cref="ListPageAsync"/>.</summary>
    async ValueTask<IReadOnlyList<UsageDayCount>> CountByDayAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        CancellationToken cancellationToken = default)
    {
        var timestamps = new List<DateTimeOffset>();
        await foreach (var row in ReadWindowAsync(tenantId, since, untilExclusive, cancellationToken)) timestamps.Add(row.Timestamp);
        return UsageRollupFold.CountByDay(timestamps);
    }

    /// <summary>The timestamps of the tenant's oldest and newest row, or <see langword="null"/> when it has none. The default scans <see cref="ListPageAsync"/>.</summary>
    async ValueTask<UsageLedgerBounds?> GetBoundsAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        DateTimeOffset? oldest = null;
        DateTimeOffset? newest = null;
        await foreach (var row in ReadWindowAsync(tenantId, null, null, cancellationToken))
        {
            oldest ??= row.Timestamp;
            newest = row.Timestamp;
        }

        return oldest is { } first && newest is { } last ? new UsageLedgerBounds(first, last) : null;
    }

    /// <summary>
    /// Rewrites <c>Cost</c> and <c>Currency</c> of the listed rows of the tenant in place and stamps <c>RepricedAt</c> (the administrator's
    /// repricing action); returns how many rows changed. A store that cannot do it throws <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<int> UpdateCostsAsync(
        string tenantId,
        IReadOnlyList<UsageCostUpdate> updates,
        DateTimeOffset repricedAt,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} cannot rewrite the cost of ledger rows.");

    /// <summary>
    /// Deletes the oldest <paramref name="limit"/> rows of the tenant strictly before <paramref name="before"/> (raw-row retention) and returns
    /// how many were deleted. A store that cannot do it throws <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<int> DeleteBeforeAsync(
        string tenantId,
        DateTimeOffset before,
        int limit,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} cannot delete ledger rows.");

    /// <summary>
    /// Whether <see cref="DeleteByIdsAsync"/> works. Raw-row retention then deletes exactly the rows it checked, so a row written while it
    /// deletes is kept; with a store that answers <see langword="false"/> (the default) it deletes by time with <see cref="DeleteBeforeAsync"/>.
    /// </summary>
    bool SupportsDeleteByIds => false;

    /// <summary>
    /// Deletes the ledger rows of the tenant with these ids and returns how many were deleted; an unknown id or one of another tenant is
    /// ignored. A store that cannot do it throws <see cref="NotSupportedException"/> and leaves <see cref="SupportsDeleteByIds"/> false.
    /// </summary>
    ValueTask<int> DeleteByIdsAsync(
        string tenantId,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} cannot delete ledger rows by id.");

    /// <summary>Reads the window page by page; since is inclusive and untilExclusive exclusive (either may be open).</summary>
    private async IAsyncEnumerable<EmbeddingUsageRecord> ReadWindowAsync(
        string tenantId,
        DateTimeOffset? since,
        DateTimeOffset? untilExclusive,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        UsagePageCursor? cursor = null;
        var until = untilExclusive?.AddTicks(-1);
        for (;;)
        {
            var page = await ListPageAsync(tenantId, since, until, cursor, FallbackPageSize, cancellationToken);
            foreach (var row in page)
            {
                if (untilExclusive is { } bound && row.Timestamp >= bound) continue;
                yield return row;
            }

            if (page.Count < FallbackPageSize) yield break;
            cursor = new UsagePageCursor(page[^1].Timestamp, page[^1].Id);
        }
    }
}
