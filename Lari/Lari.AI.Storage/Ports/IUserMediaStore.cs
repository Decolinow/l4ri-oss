using Lari.AI.Core.UserMedia.Domain;

namespace Lari.AI.Storage.Ports;

/// <summary>
/// A per-user store of files that expire and that only their owner can read. It is a port next to <see cref="IObjectStorage"/> and
/// does not replace it: the bytes go to the provider resolved for the <c>user-media</c> usage, the index is an
/// <c>IUserMediaRecordStore</c>. Every method that reads takes the caller's tenant and owner; another user's media and an unknown id
/// give the same answer. See the user media store guide in the storage documentation.
/// </summary>
public interface IUserMediaStore
{
    /// <summary>
    /// Stores <paramref name="content"/> for the owner under a random id and returns its record. Throws
    /// <see cref="UserMediaQuotaExceededException"/> before storing a byte when the owner is over the item or byte quota, and
    /// <see cref="InvalidDataException"/> (after removing the object) when the stream does not hold exactly the declared size.
    /// </summary>
    Task<UserMediaRecord> PutAsync(
        string tenantId,
        string ownerUserId,
        UserMediaPutRequest request,
        Stream content,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The owner's record, or <c>null</c> when there is none. A record past its expiry is returned with state
    /// <see cref="UserMediaState.Expired"/> even before the sweeper has run.
    /// </summary>
    Task<UserMediaRecord?> GetRecordAsync(
        string tenantId,
        string ownerUserId,
        string mediaId,
        CancellationToken cancellationToken = default);

    /// <summary>Opens the content, or a byte range of it. The result says why nothing is returned (not found, expired, deleted, bad range).</summary>
    Task<UserMediaReadResult> OpenReadAsync(
        string tenantId,
        string ownerUserId,
        string mediaId,
        UserMediaByteRange? range,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// A short access for an element that cannot send an <c>Authorization</c> header: the provider signed URL when the provider
    /// can sign one (and the access mode allows it), else a host token. Returns <c>null</c> when the media is not the owner's, is
    /// expired or is deleted. Throws <see cref="InvalidOperationException"/> when only a host token is possible and no token
    /// protector is registered.
    /// </summary>
    Task<UserMediaAccessGrant?> CreateAccessAsync(
        string tenantId,
        string ownerUserId,
        string mediaId,
        UserMediaDisposition disposition,
        TimeSpan ttl,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the bytes at once and keeps a tombstone. Returns <c>false</c> when the owner has no live media with that id.</summary>
    Task<bool> DeleteAsync(
        string tenantId,
        string ownerUserId,
        string mediaId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the bytes of every live media item of the owner at once and keeps a tombstone for each, as <see cref="DeleteAsync"/> does,
    /// for the deletion of an account. Returns how many items were deleted. An item whose bytes cannot be removed stops the call with
    /// that error, so the caller can run it again; the items already deleted stay deleted.
    /// </summary>
    Task<int> DeleteAllForUserAsync(
        string tenantId,
        string ownerUserId,
        CancellationToken cancellationToken = default);

    /// <summary>The owner's media metadata in any state, newest first. Expired records report state <see cref="UserMediaState.Expired"/>.</summary>
    Task<IReadOnlyList<UserMediaRecord>> ListAsync(
        string tenantId,
        string ownerUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Like <see cref="ListAsync"/>, but only the media stored with exactly this <c>CorrelationId</c>. A producer that looks for its
    /// own items uses it instead of reading the owner's whole library. The default implementation filters <see cref="ListAsync"/>.
    /// </summary>
    async Task<IReadOnlyList<UserMediaRecord>> ListByCorrelationAsync(
        string tenantId,
        string ownerUserId,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        var records = await ListAsync(tenantId, ownerUserId, cancellationToken).ConfigureAwait(false);
        return records.Where(record => string.Equals(record.CorrelationId, correlationId, StringComparison.Ordinal)).ToArray();
    }

    /// <summary>
    /// Deletes the bytes of every record that expired at or before <paramref name="now"/> (all tenants), marks it
    /// <see cref="UserMediaState.Expired"/>, and removes the tombstones older than the tombstone retention. <paramref name="batch"/>
    /// is the page size; one call walks the whole backlog once, and a record that fails is counted and left for the next call.
    /// </summary>
    Task<UserMediaExpiryResult> ExpireDueAsync(DateTimeOffset now, int batch, CancellationToken cancellationToken = default);
}

/// <summary>What to store. The file name of the user is not part of it: it never reaches the key.</summary>
/// <param name="ContentType">The media type of the bytes (<c>type/subtype</c>).</param>
/// <param name="SizeBytes">The exact size of the stream, at least 1.</param>
/// <param name="Source">Who produced the media (for example <c>chat-upload</c>).</param>
/// <param name="SessionId">The chat session, when there is one.</param>
/// <param name="CorrelationId">An id the producer uses to find the media again.</param>
/// <param name="Retention">A retention for this item (clamped to the allowed range); <c>null</c> uses <c>Lari:UserMedia:RetentionDays</c>.</param>
/// <param name="Width">Pixel width of an image, measured by the caller from the bytes; kept on the record. <c>null</c> for other media.</param>
/// <param name="Height">Pixel height of an image; see <paramref name="Width"/>.</param>
public sealed record UserMediaPutRequest(
    string ContentType,
    long SizeBytes,
    string Source,
    string? SessionId = null,
    string? CorrelationId = null,
    TimeSpan? Retention = null,
    int? Width = null,
    int? Height = null);

/// <summary>The <c>Content-Disposition</c> a delivery asks for.</summary>
public enum UserMediaDisposition
{
    /// <summary>Shown in the page.</summary>
    Inline,

    /// <summary>Offered as a download.</summary>
    Attachment,
}

/// <summary>
/// An HTTP-style byte range. <c>From-To</c> (both inclusive), <c>From-</c> (<paramref name="To"/> null), or the last
/// <paramref name="To"/> bytes (<paramref name="From"/> null).
/// </summary>
/// <param name="From">The first byte, or <c>null</c> for a suffix range.</param>
/// <param name="To">The last byte (inclusive), the suffix length when <paramref name="From"/> is <c>null</c>, or <c>null</c> for "to the end".</param>
public readonly record struct UserMediaByteRange(long? From, long? To);

/// <summary>Why a read returned no content, or <see cref="Ok"/>.</summary>
public enum UserMediaReadStatus
{
    /// <summary>The content is open.</summary>
    Ok,

    /// <summary>No media of this owner has that id (also another user's media and an object that is missing from the provider).</summary>
    NotFound,

    /// <summary>The retention ended.</summary>
    Expired,

    /// <summary>The owner deleted it.</summary>
    Deleted,

    /// <summary>The range does not overlap the content.</summary>
    RangeNotSatisfiable,
}

/// <summary>
/// The result of <see cref="IUserMediaStore.OpenReadAsync"/>. Dispose it to close the stream.
/// </summary>
public sealed class UserMediaReadResult : IAsyncDisposable
{
    private UserMediaReadResult(UserMediaReadStatus status, UserMediaRecord? record, Stream? content, long rangeStart, long rangeLength, long totalLength, bool partial)
    {
        Status = status;
        Record = record;
        Content = content;
        RangeStart = rangeStart;
        RangeLength = rangeLength;
        TotalLength = totalLength;
        IsPartial = partial;
    }

    /// <summary>The outcome.</summary>
    public UserMediaReadStatus Status { get; }

    /// <summary>The record, when the media exists for the owner (also for expired, deleted and unsatisfiable-range answers).</summary>
    public UserMediaRecord? Record { get; }

    /// <summary>The bytes to send (only the requested range), or <c>null</c> unless <see cref="Status"/> is <see cref="UserMediaReadStatus.Ok"/>.</summary>
    public Stream? Content { get; }

    /// <summary>The offset of the first byte served.</summary>
    public long RangeStart { get; }

    /// <summary>The number of bytes served.</summary>
    public long RangeLength { get; }

    /// <summary>The size of the whole media.</summary>
    public long TotalLength { get; }

    /// <summary>Whether a range narrower than the whole media was served.</summary>
    public bool IsPartial { get; }

    /// <summary>A result without content.</summary>
    public static UserMediaReadResult Failed(UserMediaReadStatus status, UserMediaRecord? record = null)
        => new(status, record, null, 0, 0, record?.SizeBytes ?? 0, false);

    /// <summary>A result that serves <paramref name="content"/>.</summary>
    public static UserMediaReadResult Opened(UserMediaRecord record, Stream content, long rangeStart, long rangeLength, bool partial)
        => new(UserMediaReadStatus.Ok, record, content, rangeStart, rangeLength, record.SizeBytes, partial);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => Content?.DisposeAsync() ?? ValueTask.CompletedTask;
}

/// <summary>How a delivery reaches the bytes.</summary>
public enum UserMediaAccessMode
{
    /// <summary>The provider's own signed URL.</summary>
    SignedUrl,

    /// <summary>A token for the host route <c>GET api/lari/media/{mediaId}/shared</c>.</summary>
    HostToken,
}

/// <summary>A short access to one media item.</summary>
/// <param name="Mode">Which kind of access it is.</param>
/// <param name="Url">The provider URL for <see cref="UserMediaAccessMode.SignedUrl"/>, otherwise <c>null</c>.</param>
/// <param name="Token">The host token for <see cref="UserMediaAccessMode.HostToken"/>, otherwise <c>null</c>.</param>
/// <param name="ExpiresAt">When the access stops working.</param>
public sealed record UserMediaAccessGrant(UserMediaAccessMode Mode, string? Url, string? Token, DateTimeOffset ExpiresAt);

/// <summary>What one sweeper call did.</summary>
/// <param name="Expired">Objects deleted and records marked expired.</param>
/// <param name="Failed">Due records that could not be processed and stay for the next call.</param>
/// <param name="Purged">Tombstones removed from the index.</param>
public readonly record struct UserMediaExpiryResult(int Expired, int Failed, int Purged);

/// <summary>The owner has no room for the media: too many items or too many bytes. The web layer answers 413.</summary>
public sealed class UserMediaQuotaExceededException : Exception
{
    /// <summary>Creates the exception.</summary>
    public UserMediaQuotaExceededException(string message, string limit, long max, long current)
        : base(message)
    {
        Limit = limit;
        Max = max;
        Current = current;
    }

    /// <summary>Which limit: <c>items</c> or <c>bytes</c>.</summary>
    public string Limit { get; }

    /// <summary>The configured maximum.</summary>
    public long Max { get; }

    /// <summary>What the owner holds now.</summary>
    public long Current { get; }
}

/// <summary>The payload of a host access token.</summary>
/// <param name="TenantId">The owner's tenant.</param>
/// <param name="OwnerUserId">The owner.</param>
/// <param name="MediaId">The media the token opens.</param>
/// <param name="Disposition">The disposition the owner asked for.</param>
/// <param name="ExpiresAt">When the token stops working.</param>
public sealed record UserMediaTokenPayload(
    string TenantId,
    string OwnerUserId,
    string MediaId,
    UserMediaDisposition Disposition,
    DateTimeOffset ExpiresAt);

/// <summary>Seals and opens the host access token. It must be tamper-proof and work on every replica.</summary>
public interface IUserMediaTokenProtector
{
    /// <summary>Returns an opaque, URL-safe token for <paramref name="payload"/>.</summary>
    string Protect(UserMediaTokenPayload payload);

    /// <summary>Returns the payload, or <c>null</c> when the token is not one this protector issued. The caller checks the expiry.</summary>
    UserMediaTokenPayload? Unprotect(string token);
}
