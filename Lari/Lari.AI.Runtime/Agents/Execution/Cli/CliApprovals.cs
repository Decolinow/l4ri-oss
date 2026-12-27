using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// An approval store that keeps approvals in memory, for a single process. They are lost on restart.
/// </summary>
public sealed class InMemoryCliApprovalStore(TimeProvider? clock = null) : ICliApprovalStore
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<Guid, CliApprovalRecord> _records = new();

    private CliApprovalRecord Effective(CliApprovalRecord record) =>
        record.State is CliApprovalState.Pending or CliApprovalState.Approved && _clock.GetUtcNow() >= record.ExpiresAt
            ? record with { State = CliApprovalState.Expired }
            : record;

    private static bool SameKey(CliApprovalRecord r, string tenant, string user, string session, string operation, string hash) =>
        r.TenantId == tenant && r.UserId == user && r.SessionKey == session && r.Operation == operation && r.ArgumentsHash == hash;

    /// <inheritdoc />
    public ValueTask<CliApprovalRecord> RequestAsync(
        string tenantId, string userId, string sessionKey, string operation, string argumentsHash, string summary,
        TimeSpan timeToLive, CancellationToken cancellationToken, Guid? runId = null)
    {
        lock (_gate)
        {
            var live = _records.Values
                .Select(Effective)
                .FirstOrDefault(r => SameKey(r, tenantId, userId, sessionKey, operation, argumentsHash)
                    && r.State is CliApprovalState.Pending or CliApprovalState.Approved);
            if (live is not null) return ValueTask.FromResult(live);

            var now = _clock.GetUtcNow();
            var record = new CliApprovalRecord(Guid.NewGuid(), tenantId, userId, sessionKey, operation, argumentsHash,
                summary, CliApprovalState.Pending, now, now + timeToLive, null, runId);
            _records[record.Id] = record;
            return ValueTask.FromResult(record);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TryConsumeAsync(
        string tenantId, string userId, string sessionKey, string operation, string argumentsHash, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var approved = _records.Values.FirstOrDefault(r =>
                SameKey(r, tenantId, userId, sessionKey, operation, argumentsHash) && Effective(r).State == CliApprovalState.Approved);
            if (approved is null) return ValueTask.FromResult(false);
            _records[approved.Id] = approved with { State = CliApprovalState.Consumed };
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<CliApprovalRecord?> DecideAsync(Guid id, string tenantId, bool approve, string decidedBy, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var record) || record.TenantId != tenantId
                || Effective(record).State != CliApprovalState.Pending)
                return ValueTask.FromResult<CliApprovalRecord?>(null);
            var decided = record with { State = approve ? CliApprovalState.Approved : CliApprovalState.Rejected, DecidedBy = decidedBy };
            _records[id] = decided;
            return ValueTask.FromResult<CliApprovalRecord?>(decided);
        }
    }

    /// <inheritdoc />
    public ValueTask<CliApprovalRecord?> RevokeAsync(Guid id, string tenantId, string revokedBy, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var record) || record.TenantId != tenantId
                || Effective(record).State is not (CliApprovalState.Pending or CliApprovalState.Approved))
                return ValueTask.FromResult<CliApprovalRecord?>(null);
            var revoked = record with { State = CliApprovalState.Revoked, DecidedBy = revokedBy };
            _records[id] = revoked;
            return ValueTask.FromResult<CliApprovalRecord?>(revoked);
        }
    }

    /// <inheritdoc />
    public ValueTask<CliApprovalRecord?> GetAsync(Guid id, string tenantId, CancellationToken cancellationToken)
        => ValueTask.FromResult(_records.TryGetValue(id, out var record) && record.TenantId == tenantId ? Effective(record) : null);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<CliApprovalRecord>> ListAsync(string tenantId, string? userId, CancellationToken cancellationToken)
    {
        IReadOnlyList<CliApprovalRecord> list = _records.Values
            .Where(r => r.TenantId == tenantId && (userId is null || r.UserId == userId))
            .Select(Effective)
            .OrderByDescending(r => r.CreatedAt)
            .ToArray();
        return ValueTask.FromResult(list);
    }
}
