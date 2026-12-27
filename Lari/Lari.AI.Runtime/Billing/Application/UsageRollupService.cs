using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Shared.Concurrency;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>What one pass over the tenants did.</summary>
/// <param name="Tenants">Tenants visited (a tenant whose lease another replica holds is not).</param>
/// <param name="DaysRolled">Days built and stored.</param>
/// <param name="Failures">Days or tenants that failed; they are tried again by the next pass.</param>
public sealed record UsageRollupPassResult(int Tenants, int DaysRolled, int Failures);

/// <summary>
/// The daily usage rollup job. Every <see cref="UsageAnalyticsOptions.PassIntervalMinutes"/> it visits each active tenant under the lease
/// <c>usage-rollup:{tenantId}</c> (a null handle means another replica holds it and the tenant is skipped; without a lock service two
/// replicas may both roll a day, which is wasted work but correct, because a day is replaced atomically and its content is deterministic).
/// Per tenant:
/// <list type="number">
/// <item>A day is <em>closed</em> once <c>UtcNow &gt;= day end + GraceMinutes</c>.</item>
/// <item>It rolls the closed days that have no rollup yet, newest first and at most <see cref="UsageAnalyticsOptions.MaxDaysPerPass"/> per
/// pass, from the oldest day that has ledger or generation rows (the same code catches up a missed day and an old history: there is no
/// separate backfill and no start-day bound), the days marked dirty or written in another schema version, and the newest
/// <see cref="UsageAnalyticsOptions.RecomputeDays"/> closed days on every pass. Days before <c>RawPurgedBefore</c> are never rolled again.</item>
/// <item>Every <see cref="UsageAnalyticsOptions.VerifyIntervalHours"/> it compares the row counts of the newest
/// <see cref="UsageAnalyticsOptions.VerifyDays"/> closed days with the counts stored at the rollup; a mismatch (a late row after an outage)
/// or a missing rollup for a day with rows rolls that day.</item>
/// </list>
/// When <c>Retention:RawDays</c> is above 0 the <see cref="UsageRetentionService"/> runs after the rollup pass of each tenant, under the same lease.
/// A day with no rows still gets a rollup, so "no rows" is a rolled fact and is never scanned again. The job takes a
/// <see cref="TimeProvider"/>, so tests use a fake clock.
/// </summary>
public sealed class UsageRollupService : BackgroundService
{
    /// <summary>The lease of a tenant's pass: <c>usage-rollup:{tenantId}</c>.</summary>
    public static string LeaseKey(string tenantId) => $"usage-rollup:{tenantId}";

    /// <summary>How long a pass holds the lease of a tenant.</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(10);

    private readonly ITenantStore? _tenants;
    private readonly IUsageRollupStore? _rollups;
    private readonly UsageRollupBuilder _builder;
    private readonly IEmbeddingUsageStore? _ledger;
    private readonly IGenerationUsageStore? _generation;
    private readonly UsageAnalyticsOptions _options;
    private readonly IDistributedLockService? _locks;
    private readonly TimeProvider _time;
    private readonly ILogger<UsageRollupService>? _logger;
    private readonly UsageRetentionService? _retention;

    /// <summary>Creates the service.</summary>
    public UsageRollupService(
        ITenantStore? tenants,
        IUsageRollupStore? rollups,
        UsageRollupBuilder builder,
        UsageAnalyticsOptions options,
        IEmbeddingUsageStore? ledger = null,
        IGenerationUsageStore? generation = null,
        IDistributedLockService? locks = null,
        TimeProvider? time = null,
        ILogger<UsageRollupService>? logger = null,
        UsageRetentionService? retention = null)
    {
        _tenants = tenants;
        _rollups = rollups;
        _builder = builder;
        _options = options;
        _ledger = ledger;
        _generation = generation;
        _locks = locks;
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _retention = retention;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.RollupsEnabled || _tenants is null || _rollups is null)
        {
            return;
        }

        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(_options.PassIntervalMinutes), _time);
            do
            {
                try
                {
                    await RunPassAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    LariDiagnostics.RecordRollupFailure("pass");
                    _logger?.LogError(exception, "The usage rollup pass failed; it is tried again at the next interval.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One pass over every active tenant. A failing tenant does not stop the others.</summary>
    public async Task<UsageRollupPassResult> RunPassAsync(CancellationToken cancellationToken)
    {
        if (_tenants is null || _rollups is null)
        {
            return new UsageRollupPassResult(0, 0, 0);
        }

        var tenants = await _tenants.ListAsync(includeDeleted: false, cancellationToken);
        int visited = 0, rolled = 0, failures = 0;
        foreach (var tenant in tenants)
        {
            if (tenant.Status == Lari.AI.Core.Identity.Domain.TenantStatus.Deleted)
            {
                continue;
            }

            try
            {
                var result = await RunTenantAsync(tenant.Id, cancellationToken);
                if (result is null)
                {
                    continue;
                }

                visited++;
                rolled += result.DaysRolled;
                failures += result.Failures;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failures++;
                LariDiagnostics.RecordRollupFailure("tenant");
                _logger?.LogError(exception, "The usage rollup of a tenant failed; it is tried again at the next interval.");
            }
        }

        return new UsageRollupPassResult(visited, rolled, failures);
    }

    /// <summary>
    /// The pass of one tenant under its lease. Returns null when another replica holds the lease (the tenant is skipped).
    /// </summary>
    public async Task<UsageRollupPassResult?> RunTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        if (_rollups is null)
        {
            return null;
        }

        IDistributedLockHandle? handle = null;
        if (_locks is not null)
        {
            handle = await _locks.AcquireLockAsync(LeaseKey(tenantId), LeaseDuration, cancellationToken);
            if (handle is null)
            {
                return null;
            }
        }

        await using (handle)
        {
            if (handle is null)
            {
                return await RollAndRetainTenantAsync(tenantId, cancellationToken);
            }

            // A tenant with a lot of data can take longer than the lease: it is renewed while the pass runs, and a pass that loses it stops.
            UsageRollupPassResult? outcome = null;
            var held = await DistributedLockRenewal.RunWithRenewalAsync(
                handle,
                _time,
                async token => outcome = await RollAndRetainTenantAsync(tenantId, token),
                cancellationToken);
            if (held)
            {
                return outcome;
            }

            _logger?.LogWarning("The lease of the usage rollup of a tenant was lost while the pass ran; another replica may run it, and it stopped.");
            LariDiagnostics.RecordRollupFailure("lease_lost");
            return (outcome ?? new UsageRollupPassResult(1, 0, 0)) with { Failures = (outcome?.Failures ?? 0) + 1 };
        }
    }

    private async Task<UsageRollupPassResult> RollAndRetainTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        var result = await RollTenantAsync(tenantId, cancellationToken);
        if (_retention is not { IsActive: true })
        {
            return result;
        }

        // The retention runs after the rollup pass, under the same lease, and never fails the rollup pass.
        try
        {
            await _retention.RunTenantAsync(tenantId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LariDiagnostics.RecordRollupFailure("retention");
            _logger?.LogError(exception, "The usage retention of a tenant failed; it is tried again at the next interval.");
            return result with { Failures = result.Failures + 1 };
        }

        return result;
    }

    private async Task<UsageRollupPassResult> RollTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var state = await _rollups!.GetTenantStateAsync(tenantId, cancellationToken);
        var newestClosed = NewestClosedDay(now);
        var oldest = await OldestRowDayAsync(tenantId, cancellationToken);

        // Days before RawPurgedBefore have no raw rows any more and are never rolled again.
        var floor = state.RawPurgedBefore;
        if (oldest is { } first && floor is { } purged && first < purged) oldest = purged;

        var days = new Dictionary<DateOnly, string>();
        var verifyDue = state.LastVerificationAt is not { } last || now - last >= TimeSpan.FromHours(_options.VerifyIntervalHours);
        var verifyFrom = newestClosed.AddDays(-(_options.VerifyDays - 1));
        var statesFrom = oldest is { } start ? (verifyDue && verifyFrom < start ? verifyFrom : start) : verifyFrom;
        if (floor is { } minimum && statesFrom < minimum) statesFrom = minimum;

        IReadOnlyList<UsageRollupDayState> states = statesFrom <= newestClosed
            ? await _rollups!.ListDayStatesAsync(tenantId, statesFrom, newestClosed, cancellationToken)
            : [];
        var byDay = states.ToDictionary(item => item.Day);

        // 1. Closed days with no rollup yet, newest first, at most MaxDaysPerPass.
        if (oldest is { } oldestDay)
        {
            var missing = 0;
            for (var day = newestClosed; day >= oldestDay && missing < _options.MaxDaysPerPass; day = day.AddDays(-1))
            {
                if (byDay.ContainsKey(day))
                {
                    continue;
                }

                days[day] = "missing";
                missing++;
            }
        }

        // 2. Days marked dirty or written in another schema version.
        foreach (var item in states.Where(item => !item.IsClean))
        {
            days.TryAdd(item.Day, "dirty");
        }

        // 3. The newest closed days, again on every pass (late rows of the last days).
        for (var offset = 0; oldest is { } firstDay && offset < _options.RecomputeDays; offset++)
        {
            var day = newestClosed.AddDays(-offset);
            if (day < firstDay) break;
            days.TryAdd(day, "recent");
        }

        // 4. The verification: row counts of the newest closed days against the counts stored at the rollup.
        var verified = false;
        var failures = 0;
        if (verifyDue && (_ledger is not null || _generation is not null))
        {
            try
            {
                foreach (var day in await MismatchedDaysAsync(tenantId, verifyFrom < statesFrom ? statesFrom : verifyFrom, newestClosed, byDay, cancellationToken))
                {
                    days.TryAdd(day, "verification");
                }

                verified = true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failures++;
                LariDiagnostics.RecordRollupFailure("verify");
                _logger?.LogError(exception, "The verification of the usage rollups failed; it is tried again at the next interval.");
            }
        }

        var rolled = 0;
        foreach (var (day, reason) in days.Where(entry => floor is not { } minimum || entry.Key >= minimum).OrderByDescending(entry => entry.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await _rollups!.ReplaceDayAsync(await _builder.BuildDayAsync(tenantId, day, cancellationToken), cancellationToken);
                rolled++;
                LariDiagnostics.RecordRollupDay(reason);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The day stays as it was (unrolled or dirty): readers use the raw rows and the next pass tries again.
                failures++;
                LariDiagnostics.RecordRollupFailure("day");
                _logger?.LogError(exception, "The usage rollup of {Day} failed; the report and the budgets read that day from the raw rows.", day);
            }
        }

        // Re-read: another replica may have saved a purge watermark while this pass ran.
        var latest = await _rollups!.GetTenantStateAsync(tenantId, cancellationToken);
        await _rollups!.SaveTenantStateAsync(
            latest with
            {
                TenantId = tenantId,
                LastPassAt = now,
                LastVerificationAt = verified ? now : latest.LastVerificationAt,
                UpdatedAt = now
            },
            cancellationToken);
        return new UsageRollupPassResult(1, rolled, failures);
    }

    /// <summary>The newest day that is closed: its end plus the grace window has passed.</summary>
    internal DateOnly NewestClosedDay(DateTimeOffset now)
        => UsageRollupFold.DayOf(now - TimeSpan.FromMinutes(_options.GraceMinutes)).AddDays(-1);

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

    /// <summary>The days of the range whose stored row counts differ from the raw stores, or that have rows and no rollup.</summary>
    private async Task<IReadOnlyList<DateOnly>> MismatchedDaysAsync(
        string tenantId, DateOnly from, DateOnly toInclusive, Dictionary<DateOnly, UsageRollupDayState> states, CancellationToken cancellationToken)
    {
        var since = UsageRollupBuilder.StartOf(from);
        var untilExclusive = UsageRollupBuilder.StartOf(toInclusive.AddDays(1));
        var ledger = _ledger is null
            ? []
            : (await _ledger.CountByDayAsync(tenantId, since, untilExclusive, cancellationToken)).ToDictionary(item => item.Day, item => item.Rows);
        var generation = _generation is null
            ? []
            : (await _generation.CountByDayAsync(tenantId, since, untilExclusive, cancellationToken)).ToDictionary(item => item.Day, item => item.Rows);

        var mismatched = new List<DateOnly>();
        for (var day = from; day <= toInclusive; day = day.AddDays(1))
        {
            var ledgerRows = ledger.GetValueOrDefault(day);
            var generationRows = generation.GetValueOrDefault(day);
            if (states.TryGetValue(day, out var state))
            {
                if (state.LedgerRows != ledgerRows || state.GenerationRows != generationRows) mismatched.Add(day);
            }
            else if (ledgerRows > 0 || generationRows > 0)
            {
                mismatched.Add(day);
            }
        }

        return mismatched;
    }
}
