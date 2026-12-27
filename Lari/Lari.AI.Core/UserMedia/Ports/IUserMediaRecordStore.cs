using Lari.AI.Core.UserMedia.Domain;

namespace Lari.AI.Core.UserMedia.Ports;

/// <summary>
/// The index of the per-user media store, kept in the application database because <c>IObjectStorage.ListAsync</c> carries no
/// dates. Every owner-scoped method takes the tenant and the owner together with the media id, so a record of another user is
/// indistinguishable from a missing one. Tenant and owner ids are compared exactly (ordinal).
/// </summary>
public interface IUserMediaRecordStore
{
    /// <summary>Stores a new record. Throws when the media id already exists.</summary>
    ValueTask InsertAsync(UserMediaRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a new record only when the owner's live usage (<see cref="UserMediaState.Available"/> records that expire after <paramref name="now"/>)
    /// plus this record stays within <paramref name="maxItems"/> and <paramref name="maxBytes"/>. The count, the check and the insert are one
    /// step that is serialized per tenant and owner across every replica that shares the index, so parallel uploads of one owner cannot
    /// all pass the limit. Throws when the media id already exists.
    /// </summary>
    ValueTask<UserMediaQuotaInsert> InsertWithinQuotaAsync(
        UserMediaRecord record, int maxItems, long maxBytes, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>The record of the owner, or <c>null</c> when there is none for this tenant, owner and id.</summary>
    ValueTask<UserMediaRecord?> GetAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken cancellationToken = default);

    /// <summary>Replaces the record with the same tenant, owner and id. Returns whether it existed.</summary>
    ValueTask<bool> ReplaceAsync(UserMediaRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the record with the same tenant, owner and id only while the stored record is still in state
    /// <paramref name="expected"/>, as one atomic step. Returns <c>false</c> when the record is missing or has moved to another
    /// state in the meantime (for example deleted while a sweep that read it earlier was running); nothing is written then.
    /// </summary>
    ValueTask<bool> ReplaceIfStateAsync(UserMediaRecord record, UserMediaState expected, CancellationToken cancellationToken = default);

    /// <summary>Removes the record. Returns whether it existed.</summary>
    ValueTask<bool> RemoveAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken cancellationToken = default);

    /// <summary>Every record of the owner in any state, newest first.</summary>
    ValueTask<IReadOnlyList<UserMediaRecord>> ListByOwnerAsync(string tenantId, string ownerUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The owner's records, in any state, whose <c>CorrelationId</c> is exactly <paramref name="correlationId"/> (ordinal), newest
    /// first. The default implementation filters <see cref="ListByOwnerAsync"/>; a store that keeps an index overrides it.
    /// </summary>
    async ValueTask<IReadOnlyList<UserMediaRecord>> ListByCorrelationAsync(
        string tenantId, string ownerUserId, string correlationId, CancellationToken cancellationToken = default)
    {
        var records = await ListByOwnerAsync(tenantId, ownerUserId, cancellationToken).ConfigureAwait(false);
        return records.Where(record => string.Equals(record.CorrelationId, correlationId, StringComparison.Ordinal)).ToArray();
    }

    /// <summary>The count and total size of the owner's records that are <see cref="UserMediaState.Available"/> and expire after <paramref name="now"/>.</summary>
    ValueTask<UserMediaUsage> GetUsageAsync(string tenantId, string ownerUserId, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Available records of any tenant whose <c>ExpiresAt</c> is at or before <paramref name="now"/>, ordered by
    /// (<c>ExpiresAt</c>, <c>MediaId</c>), starting after <paramref name="after"/> when given, at most <paramref name="limit"/>.
    /// </summary>
    ValueTask<IReadOnlyList<UserMediaRecord>> ListDueAsync(DateTimeOffset now, int limit, UserMediaDueCursor? after = null, CancellationToken cancellationToken = default);

    /// <summary>Records that are not available and whose <c>ExpiresAt</c> is at or before <paramref name="olderThan"/>, at most <paramref name="limit"/>.</summary>
    ValueTask<IReadOnlyList<UserMediaRecord>> ListTombstonesAsync(DateTimeOffset olderThan, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes or renews the named lease for <paramref name="holder"/> until <c>now + duration</c> when nobody else holds an unexpired
    /// one. Returns whether the caller holds it.
    /// </summary>
    ValueTask<bool> TryAcquireLeaseAsync(string name, string holder, DateTimeOffset now, TimeSpan duration, CancellationToken cancellationToken = default);

    /// <summary>Releases the lease when <paramref name="holder"/> holds it.</summary>
    ValueTask ReleaseLeaseAsync(string name, string holder, CancellationToken cancellationToken = default);
}

/// <summary>The outcome of <see cref="IUserMediaRecordStore.InsertWithinQuotaAsync"/>.</summary>
/// <param name="Inserted">Whether the record was stored.</param>
/// <param name="ExceededLimit"><c>items</c> or <c>bytes</c> when the record was refused for that limit; <c>null</c> when it was stored.</param>
/// <param name="CurrentItems">The live items of the owner before this record.</param>
/// <param name="CurrentBytes">The live bytes of the owner before this record.</param>
public sealed record UserMediaQuotaInsert(bool Inserted, string? ExceededLimit, int CurrentItems, long CurrentBytes)
{
    /// <summary>Checks the limits against the owner's usage: <c>null</c> when the record fits, else the limit it breaks.</summary>
    public static string? Check(UserMediaUsage usage, long sizeBytes, int maxItems, long maxBytes)
        => usage.Items + 1 > maxItems ? "items" : usage.Bytes + sizeBytes > maxBytes ? "bytes" : null;

    /// <summary>The outcome for a record that was stored or refused, given the usage it was checked against.</summary>
    public static UserMediaQuotaInsert From(UserMediaUsage usage, string? exceeded)
        => new(exceeded is null, exceeded, usage.Items, usage.Bytes);
}

/// <summary>The position after which <see cref="IUserMediaRecordStore.ListDueAsync"/> continues.</summary>
/// <param name="ExpiresAt">The <c>ExpiresAt</c> of the last record seen.</param>
/// <param name="MediaId">The <c>MediaId</c> of the last record seen.</param>
public sealed record UserMediaDueCursor(DateTimeOffset ExpiresAt, string MediaId);
