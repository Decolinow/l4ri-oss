using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// A session store that keeps sessions in memory, for a single process. They are lost on restart.
/// </summary>
public sealed class InMemoryCliSessionStore(TimeProvider? clock = null) : ICliSessionStore
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<(string Tenant, string Key), CliSessionRecord> _records = [];

    /// <inheritdoc />
    public ValueTask<CliSessionLease> AcquireAsync(
        string tenantId, string sessionKey, string profileId, string profileRevision, string connectionId, string connectionRevision,
        string model, int cursor, TimeSpan timeToLive, TimeSpan leaseFor, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var superseded = new List<Guid>();
            if (_records.TryGetValue((tenantId, sessionKey), out var existing))
            {
                // A held lease means a concurrent attempt: this one runs from the transcript and persists nothing.
                if (existing.LockedUntil is { } until && until > now)
                    return ValueTask.FromResult(new CliSessionLease(existing, false, false, superseded));

                var sameRoute = existing.ProfileId == profileId && existing.ProfileRevision == profileRevision
                    && existing.ConnectionId == connectionId && existing.ConnectionRevision == connectionRevision && existing.Model == model;
                if (sameRoute && existing.ExpiresAt > now && existing.ExternalId is not null && existing.Cursor == cursor)
                {
                    var leased = existing with { LockedUntil = now + leaseFor };
                    _records[(tenantId, sessionKey)] = leased;
                    return ValueTask.FromResult(new CliSessionLease(leased, true, true, superseded));
                }
                superseded.Add(existing.Id);
            }

            var created = new CliSessionRecord(Guid.NewGuid(), tenantId, sessionKey, profileId, profileRevision, connectionId,
                connectionRevision, model, null, cursor, now + timeToLive, now + leaseFor);
            _records[(tenantId, sessionKey)] = created;
            return ValueTask.FromResult(new CliSessionLease(created, false, true, superseded));
        }
    }

    /// <inheritdoc />
    public ValueTask CommitAsync(Guid id, string externalId, int cursor, TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var entry = _records.FirstOrDefault(pair => pair.Value.Id == id);
            if (entry.Value is not null)
                _records[entry.Key] = entry.Value with
                {
                    ExternalId = externalId, Cursor = cursor, ExpiresAt = _clock.GetUtcNow() + timeToLive, LockedUntil = null
                };
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<Guid>> DiscardAsync(Guid id, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var entry = _records.FirstOrDefault(pair => pair.Value.Id == id);
            if (entry.Value is null) return ValueTask.FromResult<IReadOnlyList<Guid>>([id]);
            _records.Remove(entry.Key);
            return ValueTask.FromResult<IReadOnlyList<Guid>>([id]);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<Guid>> DeleteSessionAsync(string tenantId, string sessionKey, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_records.Remove((tenantId, sessionKey), out var removed)) return ValueTask.FromResult<IReadOnlyList<Guid>>([]);
            return ValueTask.FromResult<IReadOnlyList<Guid>>([removed.Id]);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<Guid>> RemoveExpiredAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var gone = _records.Where(pair => pair.Value.ExpiresAt <= now && (pair.Value.LockedUntil is null || pair.Value.LockedUntil <= now))
                .Select(pair => pair.Key).ToList();
            var ids = gone.Select(key => _records[key].Id).ToList();
            foreach (var key in gone) _records.Remove(key);
            return ValueTask.FromResult<IReadOnlyList<Guid>>(ids);
        }
    }
}

/// <summary>
/// Forgets the external CLI session of a Lari conversation that was deleted: drops its record and removes its private
/// directory, so no transcript outlives the conversation it belongs to.
/// </summary>
public sealed class CliSessionCleanup(ICliSessionStore sessions, CliAgentOptions options)
{
    /// <summary>One spelling per Lari session id, so a differently cased id still finds the same record.</summary>
    public static string Key(string sessionId) => Guid.TryParse(sessionId, out var guid) ? guid.ToString() : sessionId;

    /// <summary>Deletes the session of a Lari session and removes its directories.</summary>
    public async ValueTask ForgetAsync(string tenantId, string sessionKey, CancellationToken cancellationToken)
    {
        foreach (var id in await sessions.DeleteSessionAsync(tenantId, Key(sessionKey), cancellationToken))
        {
            CliSessionVault.Delete(CliSessionVault.SessionDirectory(options, id));
        }
    }
}
