using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// Append-only store used by budget enforcement and usage reporting for creative generation. The caller of a
/// generation client records usage, once per successful provider call; providers and the framework never record.
/// </summary>
public interface IGenerationUsageStore
{
    /// <summary>
    /// Appends one row. When <see cref="GenerationUsageRecord.IdempotencyKey"/> is set, a second record with the same
    /// (<see cref="GenerationUsageRecord.TenantId"/>, key) is ignored and the call still succeeds; a blank key means
    /// no key. The key is scoped to the tenant.
    /// </summary>
    ValueTask RecordAsync(GenerationUsageRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the generation records of the tenant, up to <paramref name="limit"/> rows, optionally filtered by user, provider and time range.
    /// </summary>
    ValueTask<IReadOnlyList<GenerationUsageRecord>> ListAsync(
        string tenantId,
        string? userId = null,
        string? providerName = null,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        int limit = 5_000,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sums the generation cost of the tenant inside the window, grouped by user, agent and currency, without a row
    /// limit. Budget enforcement reads this instead of <see cref="ListAsync"/>, which stops at <c>limit</c> rows.
    /// </summary>
    ValueTask<IReadOnlyList<GenerationUsageTotal>> SumAsync(
        string tenantId,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        CancellationToken cancellationToken = default);

    /// <summary>The most rows the default <see cref="ListPageAsync"/> reads from <see cref="ListAsync"/>.</summary>
    public const int FallbackReadLimit = 5_000;

    /// <summary>The page size of the default members that read through <see cref="ListPageAsync"/>.</summary>
    public const int FallbackPageSize = 1000;

    /// <summary>
    /// Returns up to <paramref name="pageSize"/> rows of the tenant strictly after <paramref name="after"/> in the total order
    /// <c>(Timestamp ascending, Id ascending)</c>, inside the inclusive <paramref name="since"/> and <paramref name="until"/> window
    /// (the keyset contract of the usage ledger). First-party stores override this with an indexed keyset query; the default reads
    /// at most <see cref="FallbackReadLimit"/> rows (the oldest) through <see cref="ListAsync"/> and pages over them in memory.
    /// </summary>
    async ValueTask<IReadOnlyList<GenerationUsageRecord>> ListPageAsync(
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

    /// <summary>
    /// The rollup rows (<see cref="UsageRollupKind.Generation"/>) of the tenant's generation rows inside the window, computed by the
    /// store; <paramref name="since"/> is inclusive and <paramref name="untilExclusive"/> exclusive. The default is the
    /// <see cref="UsageRollupFold"/> over <see cref="ListPageAsync"/>, reading at most <paramref name="maxRows"/> rows.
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

    /// <summary>How many generation rows the tenant has per UTC day inside the window (oldest day first).</summary>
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

    /// <summary>
    /// Replaces the unpriced row <paramref name="unpricedId"/> of <paramref name="tenantId"/> by the priced rows of the same call: the
    /// replacements are written first and the unpriced row is removed after, so a failure in between leaves both (the unpriced row counts nothing).
    /// </summary>
    /// <returns><see langword="true"/> when the unpriced row existed and was replaced.</returns>
    /// <exception cref="NotSupportedException">The store cannot rewrite rows.</exception>
    ValueTask<bool> ReplaceUnpricedAsync(
        string tenantId,
        Guid unpricedId,
        IReadOnlyList<GenerationUsageRecord> replacements,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} cannot rewrite generation rows.");

    /// <summary>
    /// Deletes the oldest <paramref name="limit"/> rows of the tenant strictly before <paramref name="before"/> (raw-row retention) and returns
    /// how many were deleted. A store that cannot do it throws <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<int> DeleteBeforeAsync(
        string tenantId,
        DateTimeOffset before,
        int limit,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} cannot delete generation rows.");

    /// <summary>
    /// Whether <see cref="DeleteByIdsAsync"/> works. Raw-row retention then deletes exactly the rows it checked, so a row written while it
    /// deletes is kept; with a store that answers <see langword="false"/> (the default) it deletes by time with <see cref="DeleteBeforeAsync"/>.
    /// </summary>
    bool SupportsDeleteByIds => false;

    /// <summary>
    /// Deletes the generation rows of the tenant with these ids and returns how many were deleted; an unknown id or one of another tenant is
    /// ignored. A store that cannot do it throws <see cref="NotSupportedException"/> and leaves <see cref="SupportsDeleteByIds"/> false.
    /// </summary>
    ValueTask<int> DeleteByIdsAsync(
        string tenantId,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} cannot delete generation rows by id.");

    private async IAsyncEnumerable<GenerationUsageRecord> ReadWindowAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        UsagePageCursor? cursor = null;
        var until = untilExclusive.AddTicks(-1);
        for (;;)
        {
            var page = await ListPageAsync(tenantId, since, until, cursor, FallbackPageSize, cancellationToken);
            foreach (var row in page)
            {
                if (row.Timestamp >= untilExclusive) continue;
                yield return row;
            }

            if (page.Count < FallbackPageSize) yield break;
            cursor = new UsagePageCursor(page[^1].Timestamp, page[^1].Id);
        }
    }
}
