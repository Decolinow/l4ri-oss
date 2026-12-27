using Lari.AI.Core.BackgroundActions.Domain;

namespace Lari.AI.Core.BackgroundActions.Ports;

/// <summary>
/// Durable storage of background actions. Every write is a compare-and-set on <see cref="BackgroundAction.Version"/>, so two
/// replicas that race for the same action cannot both win; that, not a lock, is what makes a claim exclusive. Reads that take a
/// tenant return nothing for another tenant's action.
/// </summary>
public interface IBackgroundActionStore
{
    /// <summary>
    /// Clears the copied names of <paramref name="userId"/> (<see cref="BackgroundAction.UserName"/> and
    /// <see cref="BackgroundAction.DecidedByName"/>) in the tenant, for the erasure of that person's data. Returns how many names were
    /// cleared. The default does nothing, for a store that keeps no name; a decorator must forward it.
    /// </summary>
    ValueTask<long> ForgetActorNameAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0L);

    /// <summary>
    /// Stores <paramref name="action"/> unless an action with the same tenant and <see cref="BackgroundAction.IdempotencyKey"/>
    /// exists, in which case that one is returned and nothing is written. <c>Created</c> tells which happened. The stored action has
    /// <see cref="BackgroundAction.Version"/> 1.
    /// </summary>
    ValueTask<(BackgroundAction Action, bool Created)> CreateIfAbsentAsync(BackgroundAction action, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores <paramref name="action"/> only when the user and the tenant are within <paramref name="limits"/>, counting and inserting as
    /// one atomic step so two replicas cannot both pass the check. When an action with the same tenant and
    /// <see cref="BackgroundAction.IdempotencyKey"/> already exists it is returned with <c>Created</c> false and nothing is refused (the
    /// replay rule of <see cref="CreateIfAbsentAsync"/>). A refusal names the limit that was reached and writes nothing.
    /// </summary>
    /// <remarks>
    /// The default implementation counts and then inserts, which is not atomic across processes: it keeps a third-party store compiling,
    /// and a durable store overrides it (MongoDB with a per-tenant gate, PostgreSQL with a per-tenant advisory lock).
    /// </remarks>
    async ValueTask<BackgroundActionAdmission> CreateWithinLimitsAsync(
        BackgroundAction action, BackgroundActionLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(limits);
        var activeForUser = await ListAsync(
            new BackgroundActionQuery(action.TenantId) { UserId = action.UserId, Statuses = limits.ActiveStatuses, Limit = limits.MaxActivePerUser },
            cancellationToken).ConfigureAwait(false);
        if (activeForUser.Count >= limits.MaxActivePerUser)
        {
            return new BackgroundActionAdmission(action, false, BackgroundActionLimit.ActivePerUser);
        }

        if (await CountByStatusAsync(action.TenantId, limits.ActiveStatuses, cancellationToken).ConfigureAwait(false) >= limits.MaxActivePerTenant)
        {
            return new BackgroundActionAdmission(action, false, BackgroundActionLimit.ActivePerTenant);
        }

        if (limits.MaxPendingPerUser is { } maxPending)
        {
            var waiting = await ListAsync(
                new BackgroundActionQuery(action.TenantId)
                {
                    UserId = action.UserId,
                    Statuses = [BackgroundActionStatus.PendingApproval],
                    Limit = maxPending
                },
                cancellationToken).ConfigureAwait(false);
            if (waiting.Count >= maxPending)
            {
                return new BackgroundActionAdmission(action, false, BackgroundActionLimit.PendingPerUser);
            }
        }

        var (stored, created) = await CreateIfAbsentAsync(action, cancellationToken).ConfigureAwait(false);
        return new BackgroundActionAdmission(stored, created, BackgroundActionLimit.None);
    }

    /// <summary>Returns the action, or <c>null</c> when the tenant has none with that id.</summary>
    ValueTask<BackgroundAction?> GetAsync(string tenantId, string actionId, CancellationToken cancellationToken = default);

    /// <summary>The newest-first page described by <paramref name="query"/>; the query's tenant is always applied.</summary>
    ValueTask<IReadOnlyList<BackgroundAction>> ListAsync(BackgroundActionQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the tenant's actions whose status is one of <paramref name="statuses"/> (no status counts nothing). Another tenant's
    /// actions are never counted. A required member: a decorator must forward it.
    /// </summary>
    ValueTask<int> CountByStatusAsync(string tenantId, IReadOnlyList<BackgroundActionStatus> statuses, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the stored action with <paramref name="next"/> (stored with <c>Version = expectedVersion + 1</c>) when the stored version
    /// is <paramref name="expectedVersion"/>. Returns the stored value, or <c>null</c> when the action is gone or someone else changed it
    /// first (nothing is written then). Callers re-read and decide again.
    /// </summary>
    ValueTask<BackgroundAction?> TryUpdateAsync(BackgroundAction next, long expectedVersion, CancellationToken cancellationToken = default);

    /// <summary>Approved actions of any tenant whose retry time has come, oldest first. For the executor; not for tenant-facing reads.</summary>
    ValueTask<IReadOnlyList<BackgroundAction>> ListClaimableAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default);

    /// <summary>Running actions of any tenant whose lease ended before <paramref name="now"/>, oldest first. For crash recovery.</summary>
    ValueTask<IReadOnlyList<BackgroundAction>> ListStaleRunningAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default);

    /// <summary>Pending actions of any tenant whose <see cref="BackgroundAction.ExpiresAt"/> has passed, oldest first. For the expiry sweep.</summary>
    ValueTask<IReadOnlyList<BackgroundAction>> ListExpiredPendingAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// When the oldest action that still waits for a decision (<see cref="BackgroundActionStatus.PendingApproval"/>, any tenant) was requested,
    /// or <c>null</c> when none waits. For the pending-age gauge, not for tenant-facing reads. The default returns <c>null</c>, which keeps a
    /// third-party store compiling; a durable store reads it with an index-ordered read of one row.
    /// </summary>
    ValueTask<DateTimeOffset?> GetOldestPendingAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<DateTimeOffset?>(null);

    /// <summary>Deletes finished actions whose <see cref="BackgroundAction.RetainUntil"/> has passed (at most <paramref name="limit"/>); returns how many.</summary>
    ValueTask<int> DeleteRetentionExpiredAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default);
}
