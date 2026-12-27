using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.BackgroundActions.Ports;

namespace Lari.AI.Runtime.BackgroundActions;

/// <summary>
/// Process-local <see cref="IBackgroundActionStore"/> for development and tests. It has the same compare-and-set contract as the
/// durable stores, but its actions are lost on restart: a host that wants background actions to survive one registers the MongoDB or
/// PostgreSQL store.
/// </summary>
public sealed class InMemoryBackgroundActionStore : IBackgroundActionStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, BackgroundAction> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Tenant, string Key), string> _idByIdempotencyKey = [];

    private readonly IUserAccessStore? _users;

    /// <summary>Creates a store that keeps no names.</summary>
    public InMemoryBackgroundActionStore() { }

    /// <summary>Creates a store that also keeps the display names the people have in <paramref name="users"/>.</summary>
    public InMemoryBackgroundActionStore(IUserAccessStore users) => _users = users;

    /// <inheritdoc />
    public ValueTask<long> ForgetActorNameAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        long changed = 0;
        lock (_gate)
        {
            foreach (var action in _byId.Values.Where(a => a.TenantId == tenantId).ToArray())
            {
                var requester = action.UserId == userId && action.UserName is not null;
                var decider = action.DecidedBy == userId && action.DecidedByName is not null;
                if (!requester && !decider) continue;
                _byId[action.Id] = action with
                {
                    UserName = requester ? null : action.UserName,
                    DecidedByName = decider ? null : action.DecidedByName
                };
                changed += (requester ? 1 : 0) + (decider ? 1 : 0);
            }
        }

        return ValueTask.FromResult(changed);
    }

    /// <inheritdoc />
    public async ValueTask<(BackgroundAction Action, bool Created)> CreateIfAbsentAsync(
        BackgroundAction action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        action = await action.WithActorNamesAsync(_users, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_idByIdempotencyKey.TryGetValue((action.TenantId, action.IdempotencyKey), out var existingId)
                && _byId.TryGetValue(existingId, out var existing))
            {
                return (existing, false);
            }

            var stored = action with { Version = 1 };
            _byId[stored.Id] = stored;
            _idByIdempotencyKey[(stored.TenantId, stored.IdempotencyKey)] = stored.Id;
            return (stored, true);
        }
    }

    /// <inheritdoc />
    public async ValueTask<BackgroundActionAdmission> CreateWithinLimitsAsync(
        BackgroundAction action, BackgroundActionLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(limits);
        cancellationToken.ThrowIfCancellationRequested();
        action = await action.WithActorNamesAsync(_users, cancellationToken);
        lock (_gate)
        {
            if (_idByIdempotencyKey.TryGetValue((action.TenantId, action.IdempotencyKey), out var existingId)
                && _byId.TryGetValue(existingId, out var existing))
            {
                return new BackgroundActionAdmission(existing, false, BackgroundActionLimit.None);
            }

            var ofTenant = _byId.Values.Where(a => string.Equals(a.TenantId, action.TenantId, StringComparison.Ordinal)).ToList();
            var ofUser = ofTenant.Where(a => string.Equals(a.UserId, action.UserId, StringComparison.Ordinal)).ToList();
            var refused = ofUser.Count(a => limits.ActiveStatuses.Contains(a.Status)) >= limits.MaxActivePerUser
                ? BackgroundActionLimit.ActivePerUser
                : ofTenant.Count(a => limits.ActiveStatuses.Contains(a.Status)) >= limits.MaxActivePerTenant
                    ? BackgroundActionLimit.ActivePerTenant
                    : limits.MaxPendingPerUser is { } maxPending
                      && ofUser.Count(a => a.Status == BackgroundActionStatus.PendingApproval) >= maxPending
                        ? BackgroundActionLimit.PendingPerUser
                        : BackgroundActionLimit.None;
            if (refused != BackgroundActionLimit.None)
            {
                return new BackgroundActionAdmission(action, false, refused);
            }

            var stored = action with { Version = 1 };
            _byId[stored.Id] = stored;
            _idByIdempotencyKey[(stored.TenantId, stored.IdempotencyKey)] = stored.Id;
            return new BackgroundActionAdmission(stored, true, BackgroundActionLimit.None);
        }
    }

    /// <inheritdoc />
    public ValueTask<BackgroundAction?> GetAsync(string tenantId, string actionId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(
                _byId.TryGetValue(actionId, out var action) && string.Equals(action.TenantId, tenantId, StringComparison.Ordinal)
                    ? action
                    : null);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> CountByStatusAsync(string tenantId, IReadOnlyList<BackgroundActionStatus> statuses, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        lock (_gate)
        {
            return ValueTask.FromResult(_byId.Values.Count(a => string.Equals(a.TenantId, tenantId, StringComparison.Ordinal) && statuses.Contains(a.Status)));
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<BackgroundAction>> ListAsync(BackgroundActionQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var hasCursor = BackgroundActionCursor.TryDecode(query.Cursor, out var cursorAt, out var cursorId);
        lock (_gate)
        {
            IEnumerable<BackgroundAction> items = _byId.Values.Where(a => string.Equals(a.TenantId, query.TenantId, StringComparison.Ordinal));
            if (query.UserId is not null) items = items.Where(a => string.Equals(a.UserId, query.UserId, StringComparison.Ordinal));
            if (query.AgentId is { } agentId) items = items.Where(a => a.AgentId == agentId);
            if (query.RunId is { } runId) items = items.Where(a => a.RunId == runId);
            if (query.SessionId is not null) items = items.Where(a => string.Equals(a.SessionId, query.SessionId, StringComparison.Ordinal));
            if (query.ToolNameFilter is { } toolName) items = items.Where(a => string.Equals(a.ToolName, toolName, StringComparison.OrdinalIgnoreCase));
            if (query.Statuses is { Count: > 0 } statuses) items = items.Where(a => statuses.Contains(a.Status));
            if (query.Since is { } since) items = items.Where(a => a.RequestedAt >= since);
            if (hasCursor) items = items.Where(a => BackgroundActionCursor.IsAfter(a, cursorAt, cursorId));

            IReadOnlyList<BackgroundAction> page = items
                .OrderByDescending(a => a.RequestedAt)
                .ThenByDescending(a => a.Id, StringComparer.Ordinal)
                .Skip(Math.Max(0, query.Offset))
                .Take(query.EffectiveLimit)
                .ToList();
            return ValueTask.FromResult(page);
        }
    }

    /// <inheritdoc />
    public async ValueTask<BackgroundAction?> TryUpdateAsync(BackgroundAction next, long expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        next = await next.WithActorNamesAsync(_users, cancellationToken);
        lock (_gate)
        {
            if (!_byId.TryGetValue(next.Id, out var current)
                || current.Version != expectedVersion
                || !string.Equals(current.TenantId, next.TenantId, StringComparison.Ordinal))
            {
                return null;
            }

            var stored = next with { Version = expectedVersion + 1 };
            _byId[stored.Id] = stored;
            return stored;
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<BackgroundAction>> ListClaimableAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<BackgroundAction> list = BackgroundActionOrdering.ClaimOrder(
                    _byId.Values.Where(a => a.Status == BackgroundActionStatus.Approved && (a.NextAttemptAt is null || a.NextAttemptAt <= now)))
                .Take(Math.Max(1, limit))
                .ToList();
            return ValueTask.FromResult(list);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<BackgroundAction>> ListStaleRunningAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<BackgroundAction> list = _byId.Values
                .Where(a => a.Status == BackgroundActionStatus.Running && a.LeaseExpiresAt is { } lease && lease < now)
                .OrderBy(a => a.LeaseExpiresAt)
                .Take(Math.Max(1, limit))
                .ToList();
            return ValueTask.FromResult(list);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<BackgroundAction>> ListExpiredPendingAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<BackgroundAction> list = _byId.Values
                .Where(a => a.Status == BackgroundActionStatus.PendingApproval && a.ExpiresAt <= now)
                .OrderBy(a => a.ExpiresAt)
                .Take(Math.Max(1, limit))
                .ToList();
            return ValueTask.FromResult(list);
        }
    }

    /// <inheritdoc />
    public ValueTask<DateTimeOffset?> GetOldestPendingAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            DateTimeOffset? oldest = null;
            foreach (var action in _byId.Values)
            {
                if (action.Status == BackgroundActionStatus.PendingApproval && (oldest is null || action.RequestedAt < oldest))
                {
                    oldest = action.RequestedAt;
                }
            }

            return ValueTask.FromResult(oldest);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteRetentionExpiredAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var expired = _byId.Values
                .Where(a => a.RetainUntil is { } until && until <= now)
                .OrderBy(a => a.RetainUntil)
                .Take(Math.Max(1, limit))
                .ToList();
            foreach (var action in expired)
            {
                _byId.Remove(action.Id);
                _idByIdempotencyKey.Remove((action.TenantId, action.IdempotencyKey));
            }

            return ValueTask.FromResult(expired.Count);
        }
    }
}
