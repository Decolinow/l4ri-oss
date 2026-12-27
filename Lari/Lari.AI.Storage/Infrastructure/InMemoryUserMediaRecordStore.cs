using System.Collections.Concurrent;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;

namespace Lari.AI.Storage.Infrastructure;

/// <summary>
/// In-memory <see cref="IUserMediaRecordStore"/> for tests and single-node hosts. Not durable and not shared between replicas: a
/// host that keeps user media in a shared provider registers a durable store (for example <c>AddLariMongoUserMediaRecordStore()</c>).
/// </summary>
public sealed class InMemoryUserMediaRecordStore : IUserMediaRecordStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, UserMediaRecord> _records = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Holder, DateTimeOffset Until)> _leases = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask InsertAsync(UserMediaRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_records.TryAdd(record.MediaId, record))
            {
                throw new InvalidOperationException("A user media record with this id already exists.");
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<UserMediaQuotaInsert> InsertWithinQuotaAsync(
        UserMediaRecord record, int maxItems, long maxBytes, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var live = _records.Values
                .Where(r => r.TenantId == record.TenantId && r.OwnerUserId == record.OwnerUserId && r.State == UserMediaState.Available && r.ExpiresAt > now)
                .ToArray();
            var usage = new UserMediaUsage(live.Length, live.Sum(r => r.SizeBytes));
            var exceeded = UserMediaQuotaInsert.Check(usage, record.SizeBytes, maxItems, maxBytes);
            if (exceeded is null && !_records.TryAdd(record.MediaId, record))
            {
                throw new InvalidOperationException("A user media record with this id already exists.");
            }

            return ValueTask.FromResult(UserMediaQuotaInsert.From(usage, exceeded));
        }
    }

    /// <inheritdoc />
    public ValueTask<UserMediaRecord?> GetAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(Owned(tenantId, ownerUserId, mediaId));
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> ReplaceAsync(UserMediaRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (Owned(record.TenantId, record.OwnerUserId, record.MediaId) is null)
            {
                return ValueTask.FromResult(false);
            }

            _records[record.MediaId] = record;
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> ReplaceIfStateAsync(UserMediaRecord record, UserMediaState expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (Owned(record.TenantId, record.OwnerUserId, record.MediaId) is not { } current || current.State != expected)
            {
                return ValueTask.FromResult(false);
            }

            _records[record.MediaId] = record;
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> RemoveAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(Owned(tenantId, ownerUserId, mediaId) is not null && _records.Remove(mediaId));
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UserMediaRecord>> ListByOwnerAsync(string tenantId, string ownerUserId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<UserMediaRecord> list = _records.Values
                .Where(r => r.TenantId == tenantId && r.OwnerUserId == ownerUserId)
                .OrderByDescending(r => r.CreatedAt)
                .ThenBy(r => r.MediaId, StringComparer.Ordinal)
                .ToArray();
            return ValueTask.FromResult(list);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UserMediaRecord>> ListByCorrelationAsync(
        string tenantId, string ownerUserId, string correlationId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<UserMediaRecord> list = _records.Values
                .Where(r => r.TenantId == tenantId && r.OwnerUserId == ownerUserId && r.CorrelationId == correlationId)
                .OrderByDescending(r => r.CreatedAt)
                .ThenBy(r => r.MediaId, StringComparer.Ordinal)
                .ToArray();
            return ValueTask.FromResult(list);
        }
    }

    /// <inheritdoc />
    public ValueTask<UserMediaUsage> GetUsageAsync(string tenantId, string ownerUserId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var live = _records.Values
                .Where(r => r.TenantId == tenantId && r.OwnerUserId == ownerUserId && r.State == UserMediaState.Available && r.ExpiresAt > now)
                .ToArray();
            return ValueTask.FromResult(new UserMediaUsage(live.Length, live.Sum(r => r.SizeBytes)));
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UserMediaRecord>> ListDueAsync(DateTimeOffset now, int limit, UserMediaDueCursor? after = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<UserMediaRecord> due = _records.Values
                .Where(r => r.State == UserMediaState.Available && r.ExpiresAt <= now)
                .OrderBy(r => r.ExpiresAt)
                .ThenBy(r => r.MediaId, StringComparer.Ordinal)
                .Where(r => after is null
                    || r.ExpiresAt > after.ExpiresAt
                    || (r.ExpiresAt == after.ExpiresAt && string.CompareOrdinal(r.MediaId, after.MediaId) > 0))
                .Take(limit)
                .ToArray();
            return ValueTask.FromResult(due);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UserMediaRecord>> ListTombstonesAsync(DateTimeOffset olderThan, int limit, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<UserMediaRecord> old = _records.Values
                .Where(r => r.State != UserMediaState.Available && r.ExpiresAt <= olderThan)
                .OrderBy(r => r.ExpiresAt)
                .Take(limit)
                .ToArray();
            return ValueTask.FromResult(old);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TryAcquireLeaseAsync(string name, string holder, DateTimeOffset now, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_leases)
        {
            if (_leases.TryGetValue(name, out var current) && current.Holder != holder && current.Until > now)
            {
                return ValueTask.FromResult(false);
            }

            _leases[name] = (holder, now + duration);
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask ReleaseLeaseAsync(string name, string holder, CancellationToken cancellationToken = default)
    {
        lock (_leases)
        {
            if (_leases.TryGetValue(name, out var current) && current.Holder == holder)
            {
                _leases.TryRemove(name, out _);
            }
        }

        return ValueTask.CompletedTask;
    }

    private UserMediaRecord? Owned(string tenantId, string ownerUserId, string mediaId)
        => _records.TryGetValue(mediaId, out var record) && record.TenantId == tenantId && record.OwnerUserId == ownerUserId
            ? record
            : null;
}
