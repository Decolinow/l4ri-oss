using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Storage.Domain;

/// <summary>
/// Builds the provider key of a user media item: <c>user-media/{hash(tenant)}/{hash(owner)}/{mediaId}</c>. Each hash is the first 32
/// lower-case hex characters of the SHA-256 of the id, so an id with unsafe characters never reaches the provider, and the user's
/// file name is not part of the key.
/// </summary>
public static class UserMediaKey
{
    /// <summary>The first segment of every key.</summary>
    public const string Prefix = "user-media";

    /// <summary>Returns the key of the item.</summary>
    public static string For(string tenantId, string ownerUserId, string mediaId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaId);
        return $"{Prefix}/{Hash(tenantId)}/{Hash(ownerUserId)}/{mediaId}";
    }

    /// <summary>A new random 128-bit media id as 32 lower-case hex characters.</summary>
    public static string NewMediaId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32].ToLowerInvariant();
}
