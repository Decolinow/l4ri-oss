namespace Lari.AI.Social.Meta.Ports;

/// <summary>
/// The upload session of a Facebook Reel that a publish attempt opened.
/// </summary>
/// <param name="VideoId">The <c>video_id</c> returned by the <c>start</c> phase.</param>
/// <param name="UploadUrl">The <c>upload_url</c> returned by the <c>start</c> phase, when there was one.</param>
/// <param name="Uploaded">True once the upload of the video content was accepted, so a retry skips it.</param>
public sealed record FacebookReelSession(string VideoId, string? UploadUrl, bool Uploaded)
{
    /// <summary>The placeholder stored while an attempt is opening the upload session; it carries no video id.</summary>
    public static FacebookReelSession Reservation { get; } = new(string.Empty, null, false);

    /// <summary>True for <see cref="Reservation"/>: an attempt holds the key but has not received a video id yet.</summary>
    public bool IsReservation => VideoId.Length == 0;
}

/// <summary>The outcome of <see cref="IFacebookReelSessionStore.TryReserveAsync"/>.</summary>
/// <param name="Acquired">True when the caller now owns the key and must open the session (or release it).</param>
/// <param name="Session">The reservation when acquired; otherwise the session or reservation another attempt stored.</param>
public sealed record FacebookReelReservation(bool Acquired, FacebookReelSession Session);

/// <summary>
/// Remembers the Reel upload session of a publish attempt, so a retry with the same idempotency key reuses the
/// <c>video_id</c> instead of opening a second session (and so possibly a second Reel).
/// </summary>
public interface IFacebookReelSessionStore
{
    /// <summary>Returns the session stored for the tenant and key, or null when none is live.</summary>
    ValueTask<FacebookReelSession?> GetAsync(string tenantId, string idempotencyKey, CancellationToken cancellationToken = default);

    /// <summary>Stores a session until <paramref name="expiresAt"/>, replacing an earlier one.</summary>
    ValueTask SetAsync(
        string tenantId,
        string idempotencyKey,
        FacebookReelSession session,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically claims the key for the caller. When nothing live is stored, a <see cref="FacebookReelSession.Reservation"/>
    /// is stored until <paramref name="expiresAt"/> and <c>Acquired</c> is true; otherwise the stored entry is returned
    /// with <c>Acquired</c> false. Two concurrent callers with the same key never both acquire it. The default
    /// implementation is a get-then-set pair kept for stores written before this member existed; it is not atomic, so
    /// a store shared by several callers must override it.
    /// </summary>
    async ValueTask<FacebookReelReservation> TryReserveAsync(
        string tenantId,
        string idempotencyKey,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        var existing = await GetAsync(tenantId, idempotencyKey, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return new FacebookReelReservation(false, existing);
        }

        await SetAsync(tenantId, idempotencyKey, FacebookReelSession.Reservation, expiresAt, cancellationToken).ConfigureAwait(false);
        return new FacebookReelReservation(true, FacebookReelSession.Reservation);
    }

    /// <summary>Forgets the session stored for the tenant and key.</summary>
    ValueTask RemoveAsync(string tenantId, string idempotencyKey, CancellationToken cancellationToken = default);
}
