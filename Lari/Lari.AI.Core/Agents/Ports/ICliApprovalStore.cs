using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Agents.Ports;

/// <summary>
/// Durable approvals for operations with effects. An operation never runs on a request: it is requested here, a human
/// decides, and the identical request that follows consumes an approval exactly once. Adapters that persist records
/// implement this port; the in-memory implementation is the default.
/// </summary>
public interface ICliApprovalStore
{
    /// <summary>
    /// Returns the live pending or approved record for the same key, or creates a pending one. Never creates a duplicate.
    /// <paramref name="runId"/> is stored on a new record, so a decision can find the run that is waiting for it.
    /// </summary>
    ValueTask<CliApprovalRecord> RequestAsync(
        string tenantId, string userId, string sessionKey, string operation, string argumentsHash, string summary,
        TimeSpan timeToLive, CancellationToken cancellationToken, Guid? runId = null);

    /// <summary>Atomically turns a live approved record for the key into consumed. False when there is none.</summary>
    ValueTask<bool> TryConsumeAsync(
        string tenantId, string userId, string sessionKey, string operation, string argumentsHash, CancellationToken cancellationToken);

    /// <summary>Approves or rejects a live pending record. Null when it does not exist in the tenant or is no longer pending.</summary>
    ValueTask<CliApprovalRecord?> DecideAsync(Guid id, string tenantId, bool approve, string decidedBy, CancellationToken cancellationToken);

    /// <summary>Withdraws a pending or approved record so it can no longer be consumed. Null when there is nothing to revoke.</summary>
    ValueTask<CliApprovalRecord?> RevokeAsync(Guid id, string tenantId, string revokedBy, CancellationToken cancellationToken);

    /// <summary>
    /// The tenant's record with this id, with expiry already applied; null when the tenant has none. The default lists the
    /// tenant's records and picks one; a durable adapter should read by id.
    /// </summary>
    async ValueTask<CliApprovalRecord?> GetAsync(Guid id, string tenantId, CancellationToken cancellationToken)
        => (await ListAsync(tenantId, null, cancellationToken)).FirstOrDefault(record => record.Id == id);

    /// <summary>Records of the tenant (optionally one user's), newest first, with expiry already applied.</summary>
    ValueTask<IReadOnlyList<CliApprovalRecord>> ListAsync(string tenantId, string? userId, CancellationToken cancellationToken);
}
