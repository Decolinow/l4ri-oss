namespace Lari.AI.Core.UserMedia.Ports;

/// <summary>
/// Reads the bytes of a user's stored media so that they can be sent to a model. Every read carries the tenant and the owner:
/// another user's item, an expired or deleted one and an unknown id give the same answer.
/// </summary>
public interface IUserMediaContentReader
{
    /// <summary>The content of the item, when the owner has it, it is still live and it is at most <paramref name="maxBytes"/>.</summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="ownerUserId">The user who must own the item.</param>
    /// <param name="mediaId">The media id.</param>
    /// <param name="maxBytes">The largest item to read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<UserMediaContent> ReadAsync(
        string tenantId, string ownerUserId, string mediaId, long maxBytes, CancellationToken cancellationToken = default);
}

/// <summary>Why <see cref="IUserMediaContentReader.ReadAsync"/> returned what it did.</summary>
public enum UserMediaContentStatus
{
    /// <summary>The bytes were read.</summary>
    Ok,

    /// <summary>The owner has no live item with that id.</summary>
    Unavailable,

    /// <summary>The item is larger than the limit of the read.</summary>
    TooLarge
}

/// <summary>The bytes of a stored item, or why there are none.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Data">The bytes when <paramref name="Status"/> is <see cref="UserMediaContentStatus.Ok"/>.</param>
/// <param name="ContentType">The media type of the bytes.</param>
public sealed record UserMediaContent(UserMediaContentStatus Status, ReadOnlyMemory<byte> Data = default, string? ContentType = null);
