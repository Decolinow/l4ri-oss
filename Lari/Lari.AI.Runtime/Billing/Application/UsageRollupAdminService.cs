using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// The administrator's view of the usage rollups of a tenant, and the manual recompute. A recompute only marks days dirty: the job
/// rebuilds them from the raw rows at its next pass, and the report and the budgets read a dirty day from the raw rows meanwhile, so
/// a recompute never changes a figure, it only refreshes the stored copy.
/// </summary>
public sealed class UsageRollupAdminService : IUsageRollupAdminService
{
    private readonly IUsageRollupStore? _rollups;
    private readonly UsageAnalyticsOptions _options;
    private readonly UsageLedgerOutbox? _outbox;
    private readonly ISecurityAuditStore? _audit;
    private readonly TimeProvider _time;

    /// <summary>Creates the service.</summary>
    public UsageRollupAdminService(
        IUsageRollupStore? rollups,
        UsageAnalyticsOptions options,
        UsageLedgerOutbox? outbox = null,
        ISecurityAuditStore? audit = null,
        TimeProvider? time = null)
    {
        _rollups = rollups;
        _options = options;
        _outbox = outbox;
        _audit = audit;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask<UsageRollupStatus> GetStatusAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var pending = _outbox?.PendingCount() ?? 0;
        if (_rollups is null)
        {
            return new UsageRollupStatus(_options.RollupsEnabled, false, null, null, 0, 0, null, null, null, _options.RetentionRawDays, pending);
        }

        var state = await _rollups.GetTenantStateAsync(tenantId, cancellationToken);
        var days = await _rollups.ListDayStatesAsync(tenantId, DateOnly.MinValue, DateOnly.MaxValue, cancellationToken);
        return new UsageRollupStatus(
            _options.RollupsEnabled,
            true,
            state.LastPassAt,
            state.LastVerificationAt,
            days.Count,
            days.Count(day => !day.IsClean),
            days.Count == 0 ? null : days.Min(day => day.Day),
            days.Count == 0 ? null : days.Max(day => day.Day),
            state.RawPurgedBefore,
            _options.RetentionRawDays,
            pending);
    }

    /// <inheritdoc />
    public ValueTask<UsageRecomputeResult> RecomputeAsync(
        string tenantId, DateOnly since, DateOnly until, CancellationToken cancellationToken = default)
        => RecomputeAsync(tenantId, null, since, until, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<UsageRecomputeResult> RecomputeAsync(
        string tenantId, string? userId, DateOnly since, DateOnly until, CancellationToken cancellationToken = default)
    {
        if (_rollups is null)
        {
            return new UsageRecomputeResult(UsageRecomputeOutcome.NoStore, 0, "This host has no rollup store (MongoDB or PostgreSQL), so there is nothing to recompute.");
        }

        if (until < since || until.DayNumber - since.DayNumber + 1 > IUsageRollupAdminService.MaxRecomputeDays)
        {
            return new UsageRecomputeResult(
                UsageRecomputeOutcome.IntervalTooLong, 0,
                $"The interval must be from 1 to {IUsageRollupAdminService.MaxRecomputeDays} days, and 'since' must not be after 'until'.");
        }

        var state = await _rollups.GetTenantStateAsync(tenantId, cancellationToken);
        if (state.RawPurgedBefore is { } purged && since < purged)
        {
            return new UsageRecomputeResult(
                UsageRecomputeOutcome.BeforeRawPurge, 0,
                $"The raw rows before {purged:yyyy-MM-dd} were deleted by the retention, so those days cannot be rebuilt.");
        }

        var existing = await _rollups.ListDayStatesAsync(tenantId, since, until, cancellationToken);
        var marked = existing.Select(day => day.Day).ToArray();
        await _rollups.MarkDirtyAsync(tenantId, marked, cancellationToken);
        if (_audit is not null)
        {
            var detail = System.Text.Json.JsonSerializer.Serialize(new
            {
                since = since.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                until = until.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                days = marked.Length
            });
            await _audit.RecordAsync(
                new SecurityAuditEntry(Guid.NewGuid(), tenantId, userId, "usage-recompute", SecurityAuditAction.UsageRecomputed, detail, _time.GetUtcNow()),
                cancellationToken);
        }

        return new UsageRecomputeResult(UsageRecomputeOutcome.Marked, marked.Length);
    }
}
