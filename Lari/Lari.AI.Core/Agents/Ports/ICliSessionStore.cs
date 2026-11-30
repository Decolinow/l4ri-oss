using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Agents.Ports;

/// <summary>
/// Stores the resumable sessions of command-line backends, one per Lari session, so a follow-up turn can continue the external session.
/// </summary>
public interface ICliSessionStore
{
    /// <summary>
    /// Finds the session for this Lari session. It is resumed only when it has not expired, was created by the same
    /// profile, connection, revisions and model, has an external id, and its cursor equals <paramref name="cursor"/>.
    /// Anything else is superseded by a fresh record. While another attempt holds the lease, nothing is persisted.
    /// </summary>
    ValueTask<CliSessionLease> AcquireAsync(
        string tenantId, string sessionKey, string profileId, string profileRevision, string connectionId, string connectionRevision,
        string model, int cursor, TimeSpan timeToLive, TimeSpan leaseFor, CancellationToken cancellationToken);

    /// <summary>Stores the external id and the new cursor, extends the expiry and releases the lease.</summary>
    ValueTask CommitAsync(Guid id, string externalId, int cursor, TimeSpan timeToLive, CancellationToken cancellationToken);

    /// <summary>Removes a record (for example after a failed attempt); returns the ids whose data should be deleted.</summary>
    ValueTask<IReadOnlyList<Guid>> DiscardAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Removes the record of a Lari session (for example when the conversation is deleted).</summary>
    ValueTask<IReadOnlyList<Guid>> DeleteSessionAsync(string tenantId, string sessionKey, CancellationToken cancellationToken);

    /// <summary>Removes expired records whose lease has ended; returns the ids whose data should be deleted.</summary>
    ValueTask<IReadOnlyList<Guid>> RemoveExpiredAsync(CancellationToken cancellationToken);
}
