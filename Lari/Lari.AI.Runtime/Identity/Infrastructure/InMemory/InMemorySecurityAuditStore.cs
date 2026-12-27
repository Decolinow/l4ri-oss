using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Runtime.Identity.Infrastructure.InMemory;

/// <summary>A security audit store that keeps entries in memory, for a single process.</summary>
public sealed class InMemorySecurityAuditStore(IUserAccessStore? users = null) : ISecurityAuditStore
{
    private readonly object _gate = new();
    private readonly List<SecurityAuditEntry> _entries = [];

    /// <inheritdoc />
    public async ValueTask RecordAsync(SecurityAuditEntry entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var named = await entry.WithActorNameAsync(users, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _entries.Add(named);
        }
    }

    /// <inheritdoc />
    public ValueTask<long> ForgetActorNameAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var changed = 0L;
        lock (_gate)
        {
            for (var index = 0; index < _entries.Count; index++)
            {
                var entry = _entries[index];
                if (entry.ActorName is null || entry.UserId != userId
                    || !entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)) continue;
                _entries[index] = entry with { ActorName = null };
                changed++;
            }
        }

        return ValueTask.FromResult(changed);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SecurityAuditEntry>> ListAsync(
        string tenantId,
        string? userId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<SecurityAuditEntry> matches = _entries
                .Where(entry => entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(userId)
                        || (entry.UserId?.Equals(userId, StringComparison.Ordinal) ?? false)))
                .OrderByDescending(entry => entry.Timestamp)
                .Take(Math.Max(1, limit))
                .ToArray();
            return ValueTask.FromResult(matches);
        }
    }

    /// <inheritdoc />
    public ValueTask<long?> CountAsync(string tenantId, string? userId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult<long?>(_entries.LongCount(entry => entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(userId)
                    || (entry.UserId?.Equals(userId, StringComparison.Ordinal) ?? false))));
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SecurityAuditEntry>> SearchPageAsync(
        string tenantId,
        SecurityAuditFilter filter,
        Lari.AI.Core.Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<SecurityAuditEntry> page = _entries
                .Where(entry => entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase) && filter.Matches(entry)
                    && (after is null
                        || entry.Timestamp < after.Timestamp
                        || (entry.Timestamp == after.Timestamp && entry.Id.CompareTo(after.Id) < 0)))
                .OrderByDescending(entry => entry.Timestamp)
                .ThenByDescending(entry => entry.Id)
                .Take(pageSize)
                .ToArray();
            return ValueTask.FromResult(page);
        }
    }

    /// <inheritdoc />
    public ValueTask<long?> CountMatchingAsync(string tenantId, SecurityAuditFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult<long?>(_entries.LongCount(entry =>
                entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase) && filter.Matches(entry)));
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SecurityAuditEntry>> ListPageAsync(
        string tenantId,
        string? userId,
        Lari.AI.Core.Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<SecurityAuditEntry> page = _entries
                .Where(entry => entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(userId)
                        || (entry.UserId?.Equals(userId, StringComparison.Ordinal) ?? false))
                    && (after is null
                        || entry.Timestamp < after.Timestamp
                        || (entry.Timestamp == after.Timestamp && entry.Id.CompareTo(after.Id) < 0)))
                .OrderByDescending(entry => entry.Timestamp)
                .ThenByDescending(entry => entry.Id)
                .Take(pageSize)
                .ToArray();
            return ValueTask.FromResult(page);
        }
    }
}
