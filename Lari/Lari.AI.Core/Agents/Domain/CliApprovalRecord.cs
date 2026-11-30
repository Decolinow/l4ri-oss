namespace Lari.AI.Core.Agents.Domain;

/// <summary>Lifecycle state of an approval requested by a command-line backend.</summary>
public enum CliApprovalState
{
    /// <summary>Waiting for a decision.</summary>
    Pending = 0,
    /// <summary>Approved and not yet used.</summary>
    Approved = 1,
    /// <summary>Rejected by the approver.</summary>
    Rejected = 2,
    /// <summary>Withdrawn after it had been granted.</summary>
    Revoked = 3,
    /// <summary>Not decided before it expired.</summary>
    Expired = 4,
    /// <summary>Approved and already used by the attempt.</summary>
    Consumed = 5
}

/// <summary>
/// One decision about one effectful operation requested by a CLI attempt. The arguments themselves are never stored,
/// only their hash and a short summary the operator can read before deciding. <see cref="RunId"/> is the run that asked, so a
/// decision can resume it; it is null for a record created without one.
/// </summary>
public sealed record CliApprovalRecord(
    Guid Id,
    string TenantId,
    string UserId,
    string SessionKey,
    string Operation,
    string ArgumentsHash,
    string Summary,
    CliApprovalState State,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string? DecidedBy = null,
    Guid? RunId = null);

/// <summary>
/// One external CLI session kept for one Lari session. It records which route created it, how much of the Lari
/// transcript it has seen (<see cref="Cursor"/>), and a lease, so a resume is only ever attempted when it is provably the
/// continuation of the same conversation on the same route.
/// </summary>
public sealed record CliSessionRecord(
    Guid Id,
    string TenantId,
    string SessionKey,
    string ProfileId,
    string ProfileRevision,
    string ConnectionId,
    string ConnectionRevision,
    string Model,
    string? ExternalId,
    int Cursor,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? LockedUntil);

/// <summary>
/// The outcome of asking for a session: resume it (<see cref="Resuming"/>), start a new persistent one, or run
/// without persistence because another attempt holds the lease (<see cref="Persistent"/> false).
/// <see cref="Superseded"/> lists records the store dropped so the caller can delete their data.
/// </summary>
public sealed record CliSessionLease(CliSessionRecord Record, bool Resuming, bool Persistent, IReadOnlyList<Guid> Superseded);
