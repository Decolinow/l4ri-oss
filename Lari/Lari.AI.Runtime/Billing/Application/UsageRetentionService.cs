using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>What one retention pass did for a tenant.</summary>
/// <param name="DaysPurged">UTC days whose raw rows were deleted.</param>
/// <param name="RowsDeleted">Ledger and generation rows deleted.</param>
/// <param name="BlockedDay">The first day that was old enough but not safe to delete yet (null when none): it is why the pass stopped.</param>
/// <param name="BlockedReason">Why <paramref name="BlockedDay"/> is not safe: no rollup, a dirty rollup, a row count that differs, or no export.</param>
/// <param name="UnseenRowsDeleted">Rows that a delete removed beyond the rows the rollup and the export were checked against: a row written
/// into a day after its last check, in the time of the delete itself. They are in neither the rollup nor the export; the pass logs them.
/// Only a store that cannot delete by id (<c>SupportsDeleteByIds</c>) can delete such a row.</param>
public sealed record UsageRetentionResult(int DaysPurged, long RowsDeleted, DateOnly? BlockedDay, string? BlockedReason, long UnseenRowsDeleted = 0);

/// <summary>
/// Raw-row retention of the usage ledger and the generation rows (<c>Billing:Analytics:Retention:RawDays</c>, off by default). It is the only
/// destructive part of the usage analytics, so a day is deleted only when all of this holds:
/// <list type="number">
/// <item>the day is older than <c>RawDays</c> full days (the current day and the <c>RawDays</c> days before it are kept);</item>
/// <item>its rollup exists, is clean (not dirty, current schema), and the live row counts of the ledger and the generation store equal the
/// counts stored at the rollup (so the rollup holds every row that is about to go);</item>
/// <item>the Parquet export has a state for the day and each dataset that has rows, and its row count equals the live count (so the files
/// hold every row that is about to go, in the version that is current after a repricing: repricing deletes the export state of the day).</item>
/// </list>
/// Days are purged oldest first and only as an unbroken run, because the single watermark <c>RawPurgedBefore</c> says that every raw row
/// before it is gone. The first unsafe day ends the pass (it is retried by the next one). After each day the watermark advances, so a crash
/// loses nothing and repeats nothing. Without an <see cref="IUsageExportStateStore"/> (no durable store) the service refuses to run.
/// There is no way back: the exported Parquet files and the rollups are what remains.
/// <para>
/// A row stamped inside an already purged day and written later (an outbox replay after more than <c>RawDays</c> days; <c>RawDays</c> is at
/// least <c>VerifyDays + 1</c> to make this a rare case) is not in the rollup or the export: the watermark never goes back, so it stays in
/// the store unseen. This is the one limit of the retention and is documented in the billing guide.
/// </para>
/// <para>
/// The counts are taken again right before the delete, so a row that lands after the check blocks the day. A store that deletes by id
/// (<c>SupportsDeleteByIds</c>, as the first-party stores do) then has the ids of the day listed, their number compared with the checked
/// count, and exactly those rows deleted: a row that lands while the delete runs is kept (and logged). A store that only deletes by time
/// cannot tell such a row apart; the pass compares what the delete removed with the checked counts and reports the difference
/// (<see cref="UsageRetentionResult.UnseenRowsDeleted"/>, a log error, and the <c>lari.retention.unseen_rows_deleted</c> counter).
/// </para>
/// </summary>
public sealed class UsageRetentionService
{
    private readonly IUsageRollupStore? _rollups;
    private readonly IEmbeddingUsageStore? _ledger;
    private readonly IGenerationUsageStore? _generation;
    private readonly IUsageExportStateStore? _export;
    private readonly UsageAnalyticsOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<UsageRetentionService>? _logger;

    /// <summary>Creates the service.</summary>
    public UsageRetentionService(
        IUsageRollupStore? rollups,
        IEmbeddingUsageStore? ledger,
        IGenerationUsageStore? generation,
        IUsageExportStateStore? export,
        UsageAnalyticsOptions options,
        TimeProvider? time = null,
        ILogger<UsageRetentionService>? logger = null)
    {
        _rollups = rollups;
        _ledger = ledger;
        _generation = generation;
        _export = export;
        _options = options;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>Whether the service will delete anything: <c>RawDays</c> above 0 and every store it needs is registered.</summary>
    public bool IsActive => _options.RetentionRawDays > 0 && _rollups is not null && _export is not null && (_ledger is not null || _generation is not null);

    /// <summary>The newest day whose raw rows may go: the day <c>RawDays</c> days before today (UTC), exclusive of the days kept.</summary>
    internal DateOnly NewestPurgeableDay(DateTimeOffset now) => UsageRollupFold.DayOf(now).AddDays(-_options.RetentionRawDays - 1);

    /// <summary>One pass for one tenant; the caller holds the rollup lease of the tenant, so two replicas never purge at once.</summary>
    public async Task<UsageRetentionResult> RunTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        if (!IsActive)
        {
            return new UsageRetentionResult(0, 0, null, null);
        }

        var now = _time.GetUtcNow();
        var last = NewestPurgeableDay(now);
        var state = await _rollups!.GetTenantStateAsync(tenantId, cancellationToken);

        // The run starts at the oldest day that still has rows, or at the watermark when that is later. Starting anywhere else would move
        // the watermark past a day that was never rolled, and the job never rolls a day before the watermark again.
        var oldest = await OldestRowDayAsync(tenantId, cancellationToken);
        if (oldest is not { } first)
        {
            return new UsageRetentionResult(0, 0, null, null);
        }

        var start = state.RawPurgedBefore is { } watermark && watermark > first ? watermark : first;
        if (start > last)
        {
            return new UsageRetentionResult(0, 0, null, null);
        }

        var rolled = await _rollups.ListDayStatesAsync(tenantId, start, last, cancellationToken);
        var exported = (await _export!.ListDaysAsync(tenantId, start, last, cancellationToken))
            .Where(item => item.Dataset is UsageExportDataset.Ledger or UsageExportDataset.Generation)
            .ToDictionary(item => (item.Day, item.Dataset));

        var purged = 0;
        long deleted = 0;
        long unseen = 0;
        DateOnly? blocked = null;
        string? reason = null;
        var expected = start;
        if (rolled.Count == 0 || rolled[0].Day != start)
        {
            (blocked, reason) = (start, "the day has no rollup yet");
        }

        IReadOnlyList<UsageRollupDayState> candidates = blocked is null ? rolled : [];
        foreach (var day in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (purged >= _options.MaxDaysPerPass)
            {
                break;
            }

            if (day.Day != expected)
            {
                (blocked, reason) = (expected, "the day has no rollup");
                break;
            }

            var (safe, why, ledgerRows, generationRows) = await CheckAsync(tenantId, day, exported, cancellationToken);
            if (!safe)
            {
                (blocked, reason) = (day.Day, why);
                break;
            }

            // Count again right before the delete: the check above read the export state and more, and a row can land meanwhile.
            var (ledgerNow, generationNow) = await CountDayAsync(tenantId, day.Day, cancellationToken);
            if (ledgerNow != ledgerRows || generationNow != generationRows)
            {
                (blocked, reason) = (day.Day, "the row counts of the stores differ from the counts stored at the rollup (a late row)");
                break;
            }

            // A store that deletes by id deletes exactly the rows listed here, once their number is the checked one (rows are only ever added).
            var ledgerIds = _ledger is { SupportsDeleteByIds: true } && ledgerRows > 0
                ? await ListDayIdsAsync(
                    (since, until, after, size) => _ledger.ListPageAsync(tenantId, since, until, after, size, cancellationToken),
                    row => new UsagePageCursor(row.Timestamp, row.Id), day.Day)
                : null;
            var generationIds = _generation is { SupportsDeleteByIds: true } && generationRows > 0
                ? await ListDayIdsAsync(
                    (since, until, after, size) => _generation.ListPageAsync(tenantId, since, until, after, size, cancellationToken),
                    row => new UsagePageCursor(row.Timestamp, row.Id), day.Day)
                : null;
            if ((ledgerIds is not null && ledgerIds.Count != ledgerRows) || (generationIds is not null && generationIds.Count != generationRows))
            {
                (blocked, reason) = (day.Day, "the row counts of the stores differ from the counts stored at the rollup (a late row)");
                break;
            }

            var end = UsageRollupBuilder.StartOf(day.Day.AddDays(1));
            long removed = 0;
            if (_ledger is not null && ledgerRows > 0)
            {
                removed += ledgerIds is null
                    ? await DeleteAllAsync((limit, token) => _ledger.DeleteBeforeAsync(tenantId, end, limit, token), cancellationToken)
                    : await DeleteIdsAsync((ids, token) => _ledger.DeleteByIdsAsync(tenantId, ids, token), ledgerIds, cancellationToken);
            }

            if (_generation is not null && generationRows > 0)
            {
                removed += generationIds is null
                    ? await DeleteAllAsync((limit, token) => _generation.DeleteBeforeAsync(tenantId, end, limit, token), cancellationToken)
                    : await DeleteIdsAsync((ids, token) => _generation.DeleteByIdsAsync(tenantId, ids, token), generationIds, cancellationToken);
            }

            if (ledgerIds is not null || generationIds is not null)
            {
                var (ledgerLeft, generationLeft) = await CountDayAsync(tenantId, day.Day, cancellationToken);
                if (ledgerLeft + generationLeft > 0)
                {
                    _logger?.LogWarning(
                        "The usage retention of a tenant kept {Rows} rows written into {Day} while it was purged; they are in neither the rollup nor the export.",
                        ledgerLeft + generationLeft, day.Day);
                }
            }

            deleted += removed;
            if (removed > ledgerRows + generationRows)
            {
                var extra = removed - ledgerRows - generationRows;
                unseen += extra;
                LariDiagnostics.RecordRetentionUnseenRows(extra);
                _logger?.LogError(
                    "The usage retention of a tenant deleted {Rows} rows beyond the {Checked} it had checked for {Day}: rows written during the delete are in neither the rollup nor the export.",
                    extra, ledgerRows + generationRows, day.Day);
            }

            await AdvanceWatermarkAsync(tenantId, day.Day.AddDays(1), cancellationToken);
            purged++;
            expected = day.Day.AddDays(1);
            LariDiagnostics.RecordRetention(ledgerRows, generationRows);
        }

        if (blocked is { } blockedDay)
        {
            _logger?.LogWarning(
                "The usage retention of a tenant stopped at {Day}: {Reason}. It is tried again at the next pass; no row of that day or later was deleted.",
                blockedDay, reason);
        }

        return new UsageRetentionResult(purged, deleted, blocked, reason, unseen);
    }

    private async Task<DateOnly?> OldestRowDayAsync(string tenantId, CancellationToken cancellationToken)
    {
        DateTimeOffset? oldest = null;
        if (_ledger is not null && await _ledger.GetBoundsAsync(tenantId, cancellationToken) is { } bounds)
        {
            oldest = bounds.Oldest;
        }

        if (_generation is not null)
        {
            var first = await _generation.ListPageAsync(tenantId, null, null, null, 1, cancellationToken);
            if (first.Count > 0 && (oldest is null || first[0].Timestamp < oldest)) oldest = first[0].Timestamp;
        }

        return oldest is { } instant ? UsageRollupFold.DayOf(instant) : null;
    }

    private async Task<(bool Safe, string? Reason, long LedgerRows, long GenerationRows)> CheckAsync(
        string tenantId,
        UsageRollupDayState rollup,
        IReadOnlyDictionary<(DateOnly Day, UsageExportDataset Dataset), UsageExportDayState> exported,
        CancellationToken cancellationToken)
    {
        if (!rollup.IsClean)
        {
            return (false, "the rollup of the day is dirty or has another schema version", 0, 0);
        }

        var since = UsageRollupBuilder.StartOf(rollup.Day);
        var until = UsageRollupBuilder.StartOf(rollup.Day.AddDays(1));
        var ledgerRows = _ledger is null ? 0 : CountOf(await _ledger.CountByDayAsync(tenantId, since, until, cancellationToken), rollup.Day);
        var generationRows = _generation is null ? 0 : CountOf(await _generation.CountByDayAsync(tenantId, since, until, cancellationToken), rollup.Day);
        if (ledgerRows != rollup.LedgerRows || generationRows != rollup.GenerationRows)
        {
            return (false, "the row counts of the stores differ from the counts stored at the rollup (a late row)", ledgerRows, generationRows);
        }

        foreach (var (dataset, rows) in new[] { (UsageExportDataset.Ledger, ledgerRows), (UsageExportDataset.Generation, generationRows) })
        {
            if (rows == 0)
            {
                continue; // the export writes no file for a day without rows of a dataset, so there is nothing to wait for
            }

            if (!exported.TryGetValue((rollup.Day, dataset), out var state))
            {
                return (false, $"the {dataset.ToString().ToLowerInvariant()} rows of the day are not exported yet", ledgerRows, generationRows);
            }

            if (state.Rows != rows)
            {
                return (false, $"the export of the {dataset.ToString().ToLowerInvariant()} rows has {state.Rows} rows but the store has {rows}", ledgerRows, generationRows);
            }
        }

        return (true, null, ledgerRows, generationRows);
    }

    private async Task<(long Ledger, long Generation)> CountDayAsync(string tenantId, DateOnly day, CancellationToken cancellationToken)
    {
        var since = UsageRollupBuilder.StartOf(day);
        var until = UsageRollupBuilder.StartOf(day.AddDays(1));
        var ledgerRows = _ledger is null ? 0 : CountOf(await _ledger.CountByDayAsync(tenantId, since, until, cancellationToken), day);
        var generationRows = _generation is null ? 0 : CountOf(await _generation.CountByDayAsync(tenantId, since, until, cancellationToken), day);
        return (ledgerRows, generationRows);
    }

    private static long CountOf(IReadOnlyList<UsageDayCount> counts, DateOnly day)
        => counts.Where(count => count.Day == day).Sum(count => count.Rows);

    /// <summary>The ids of the rows of one UTC day, read in keyset pages.</summary>
    private async Task<List<Guid>> ListDayIdsAsync<TRow>(
        Func<DateTimeOffset, DateTimeOffset, UsagePageCursor?, int, ValueTask<IReadOnlyList<TRow>>> readPage,
        Func<TRow, UsagePageCursor> keyOf,
        DateOnly day)
    {
        var since = UsageRollupBuilder.StartOf(day);
        var end = UsageRollupBuilder.StartOf(day.AddDays(1));
        var ids = new List<Guid>();
        UsagePageCursor? cursor = null;
        while (true)
        {
            var page = await readPage(since, end.AddTicks(-1), cursor, _options.RetentionBatchSize);
            ids.AddRange(page.Select(keyOf).Where(key => key.Timestamp < end).Select(key => key.Id));
            if (page.Count < _options.RetentionBatchSize) return ids;
            cursor = keyOf(page[^1]);
        }
    }

    private async Task<long> DeleteIdsAsync(
        Func<IReadOnlyCollection<Guid>, CancellationToken, ValueTask<int>> deleteBatch, List<Guid> ids, CancellationToken cancellationToken)
    {
        long total = 0;
        foreach (var batch in ids.Chunk(_options.RetentionBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            total += await deleteBatch(batch, cancellationToken);
        }

        return total;
    }

    private async Task<long> DeleteAllAsync(Func<int, CancellationToken, ValueTask<int>> deleteBatch, CancellationToken cancellationToken)
    {
        long total = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var removed = await deleteBatch(_options.RetentionBatchSize, cancellationToken);
            total += removed;
            if (removed < _options.RetentionBatchSize)
            {
                return total;
            }
        }
    }

    private async Task AdvanceWatermarkAsync(string tenantId, DateOnly purgedBefore, CancellationToken cancellationToken)
    {
        // Re-read: the rollup pass of this tenant (same lease) or another replica may have saved the state meanwhile.
        var latest = await _rollups!.GetTenantStateAsync(tenantId, cancellationToken);
        if (latest.RawPurgedBefore is { } current && current >= purgedBefore)
        {
            return;
        }

        await _rollups.SaveTenantStateAsync(latest with { TenantId = tenantId, RawPurgedBefore = purgedBefore, UpdatedAt = _time.GetUtcNow() }, cancellationToken);
    }
}
