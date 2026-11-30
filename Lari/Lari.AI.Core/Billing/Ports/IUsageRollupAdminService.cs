using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// The state of the usage rollups of one tenant, as the administrator sees it (<c>GET /api/admin/analytics/usage/rollups</c>).
/// </summary>
/// <param name="Enabled">Whether <c>Billing:Analytics:Rollups:Enabled</c> is on: the job runs and the report and the budgets read rolled days.</param>
/// <param name="StoreAvailable">Whether the host has a rollup store (MongoDB or PostgreSQL); without one every read is raw.</param>
/// <param name="RolledDays">How many UTC days have a rollup (clean or dirty).</param>
/// <param name="DirtyDays">Rolled days marked dirty or written in another schema version: the next pass rolls them again.</param>
/// <param name="RawPurgedBefore">Exclusive: days before it have no raw rows any more (raw-row retention), so they are never rolled again.</param>
/// <param name="RetentionRawDays"><c>Billing:Analytics:Retention:RawDays</c> (0 is off).</param>
/// <param name="OutboxPending">Ledger rows parked in this instance's outbox, waiting for the store.</param>
public sealed record UsageRollupStatus(
    bool Enabled,
    bool StoreAvailable,
    DateTimeOffset? LastPassAt,
    DateTimeOffset? LastVerificationAt,
    int RolledDays,
    int DirtyDays,
    DateOnly? OldestRolledDay,
    DateOnly? NewestRolledDay,
    DateOnly? RawPurgedBefore,
    int RetentionRawDays,
    int OutboxPending);

/// <summary>How a recompute request ended.</summary>
public enum UsageRecomputeOutcome
{
    /// <summary>The days were marked dirty; the next pass of the job rolls them again.</summary>
    Marked = 0,

    /// <summary>The interval is longer than the limit.</summary>
    IntervalTooLong = 1,

    /// <summary>The interval starts before <c>RawPurgedBefore</c>: the raw rows of those days are gone, so they cannot be rebuilt.</summary>
    BeforeRawPurge = 2,

    /// <summary>There is no rollup store to mark days in.</summary>
    NoStore = 3
}

/// <param name="MarkedDays">How many rolled days were marked dirty (a day that was never rolled needs no mark: the job rolls it anyway).</param>
/// <param name="Message">A sentence for the administrator when the outcome is not <see cref="UsageRecomputeOutcome.Marked"/>.</param>
public sealed record UsageRecomputeResult(UsageRecomputeOutcome Outcome, int MarkedDays, string? Message = null);

/// <summary>The administrator's view of, and the manual controls over, the usage rollups of the tenant.</summary>
public interface IUsageRollupAdminService
{
    /// <summary>The longest interval, in days, a recompute may cover.</summary>
    public const int MaxRecomputeDays = 400;

    /// <summary>Returns the rollup status of the tenant.</summary>
    ValueTask<UsageRollupStatus> GetStatusAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Marks the rolled days of <paramref name="since"/> to <paramref name="until"/> (both inclusive) dirty, so the job rebuilds them from the raw rows.</summary>
    ValueTask<UsageRecomputeResult> RecomputeAsync(
        string tenantId, DateOnly since, DateOnly until, CancellationToken cancellationToken = default)
        => RecomputeAsync(tenantId, null, since, until, cancellationToken);

    /// <summary>As above, and records an audit entry (<c>UsageRecomputed</c>) for <paramref name="userId"/>.</summary>
    ValueTask<UsageRecomputeResult> RecomputeAsync(
        string tenantId, string? userId, DateOnly since, DateOnly until, CancellationToken cancellationToken = default);
}
