namespace Lari.AI.Core.UserMedia.Domain;

/// <summary>The lifecycle state of a user media record.</summary>
public enum UserMediaState
{
    /// <summary>The bytes are stored and readable by the owner until <see cref="UserMediaRecord.ExpiresAt"/>.</summary>
    Available,

    /// <summary>The retention ended and the bytes were removed; the record stays as a tombstone for a while.</summary>
    Expired,

    /// <summary>The owner deleted the media before it expired; the record stays as a tombstone for a while.</summary>
    Deleted,
}

/// <summary>
/// The index entry of one file in the per-user media store: who owns it, where the bytes are and until when they live.
/// The record never holds the bytes and never the user's file name in the key.
/// </summary>
/// <param name="MediaId">Random 128-bit id (32 lower-case hex characters); unique across tenants.</param>
/// <param name="TenantId">The tenant of the owner.</param>
/// <param name="OwnerUserId">The only user who can read the content.</param>
/// <param name="StorageKey">The logical key in the provider resolved for the <c>user-media</c> usage.</param>
/// <param name="ContentType">The media type of the bytes.</param>
/// <param name="SizeBytes">The size of the bytes.</param>
/// <param name="Sha256">Lower-case hex SHA-256 of the bytes.</param>
/// <param name="Source">Who produced it (for example <c>chat-upload</c> or a host module name).</param>
/// <param name="CreatedAt">When the media was stored.</param>
/// <param name="ExpiresAt">When the bytes stop being readable (for a tombstone: when it was removed or deleted).</param>
/// <param name="State">The lifecycle state as stored; readers also compare <paramref name="ExpiresAt"/> with the clock.</param>
/// <param name="SessionId">The chat session the media belongs to, when there is one.</param>
/// <param name="CorrelationId">An id the producer uses to find the media again (for example a job id).</param>
/// <param name="Width">Pixel width of an image, as measured by the host that stored it; <c>null</c> for other media and for media stored without it.</param>
/// <param name="Height">Pixel height of an image; see <paramref name="Width"/>.</param>
public sealed record UserMediaRecord(
    string MediaId,
    string TenantId,
    string OwnerUserId,
    string StorageKey,
    string ContentType,
    long SizeBytes,
    string Sha256,
    string Source,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    UserMediaState State,
    string? SessionId = null,
    string? CorrelationId = null,
    int? Width = null,
    int? Height = null);

/// <summary>What an owner currently holds: the available, unexpired media.</summary>
/// <param name="Items">How many items.</param>
/// <param name="Bytes">The sum of their sizes.</param>
public readonly record struct UserMediaUsage(int Items, long Bytes);
