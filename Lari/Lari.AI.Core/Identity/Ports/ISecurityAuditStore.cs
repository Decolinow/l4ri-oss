using Lari.AI.Core.Identity.Auditing;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>Stores the security audit trail.</summary>
public interface ISecurityAuditStore
{
    /// <summary>Appends an entry.</summary>
    ValueTask RecordAsync(SecurityAuditEntry entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears <see cref="SecurityAuditEntry.ActorName"/> from the entries of <paramref name="userId"/> in the tenant, for the erasure of
    /// that person's data; the entries themselves stay. Returns how many changed. The default does nothing, for a store that keeps no name.
    /// </summary>
    ValueTask<long> ForgetActorNameAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0L);

    /// <summary>
    /// Lists entries of the tenant, optionally only those of <paramref name="userId"/>, up to <paramref name="limit"/> entries.
    /// </summary>
    ValueTask<IReadOnlyList<SecurityAuditEntry>> ListAsync(
        string tenantId,
        string? userId,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// How many entries of the tenant (of <paramref name="userId"/> only when it is not blank) the trail holds, or <c>null</c> when
    /// the store cannot tell. The default counts what <see cref="ListAsync"/> returns and answers <c>null</c> at
    /// <see cref="FallbackReadLimit"/>; the first-party stores count in the store.
    /// </summary>
    async ValueTask<long?> CountAsync(string tenantId, string? userId, CancellationToken cancellationToken = default)
    {
        var rows = await ListAsync(tenantId, userId, FallbackReadLimit, cancellationToken).ConfigureAwait(false);
        return rows.Count < FallbackReadLimit ? rows.Count : null;
    }

    /// <summary>The most entries the default <see cref="ListPageAsync"/> reads from <see cref="ListAsync"/>.</summary>
    public const int FallbackReadLimit = 50_000;

    /// <summary>
    /// Returns up to <paramref name="pageSize"/> entries of the tenant (of <paramref name="userId"/> only when it is not blank) strictly
    /// after <paramref name="after"/> in the total order <c>(Timestamp descending, Id descending)</c>: the keyset page of the audit list.
    /// The default reads at most <see cref="FallbackReadLimit"/> of the newest entries through <see cref="ListAsync"/> and pages over them
    /// in memory, so a host store that only implements <see cref="ListAsync"/> keeps working; the first-party stores override it with an
    /// indexed keyset query.
    /// </summary>
    async ValueTask<IReadOnlyList<SecurityAuditEntry>> ListPageAsync(
        string tenantId,
        string? userId,
        Lari.AI.Core.Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var rows = await ListAsync(tenantId, userId, FallbackReadLimit, cancellationToken).ConfigureAwait(false);
        return rows
            .Where(row => after is null
                || row.Timestamp < after.Timestamp
                || (row.Timestamp == after.Timestamp && row.Id.CompareTo(after.Id) < 0))
            .OrderByDescending(row => row.Timestamp)
            .ThenByDescending(row => row.Id)
            .Take(pageSize)
            .ToArray();
    }


    /// <summary>
    /// Like <see cref="ListPageAsync"/> over only the entries <paramref name="filter"/> keeps. The default filters at most
    /// <see cref="FallbackReadLimit"/> of the newest entries of <see cref="ListAsync"/> in memory; the first-party stores search the
    /// whole trail.
    /// </summary>
    async ValueTask<IReadOnlyList<SecurityAuditEntry>> SearchPageAsync(
        string tenantId,
        SecurityAuditFilter filter,
        Lari.AI.Core.Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var rows = await ListAsync(tenantId, filter.UserId, FallbackReadLimit, cancellationToken).ConfigureAwait(false);
        return rows
            .Where(filter.Matches)
            .Where(row => after is null
                || row.Timestamp < after.Timestamp
                || (row.Timestamp == after.Timestamp && row.Id.CompareTo(after.Id) < 0))
            .OrderByDescending(row => row.Timestamp)
            .ThenByDescending(row => row.Id)
            .Take(pageSize)
            .ToArray();
    }

    /// <summary>
    /// How many entries <paramref name="filter"/> keeps, or <c>null</c> when the store cannot tell. The default answers <c>null</c> when
    /// the trail reaches <see cref="FallbackReadLimit"/>.
    /// </summary>
    async ValueTask<long?> CountMatchingAsync(string tenantId, SecurityAuditFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var rows = await ListAsync(tenantId, filter.UserId, FallbackReadLimit, cancellationToken).ConfigureAwait(false);
        return rows.Count < FallbackReadLimit ? rows.Count(filter.Matches) : null;
    }
}
