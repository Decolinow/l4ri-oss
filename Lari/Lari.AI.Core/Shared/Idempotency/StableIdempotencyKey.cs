using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Core.Shared.Idempotency;

/// <summary>
/// Derives idempotency keys that are identical across processes. <see cref="string.GetHashCode()"/> is
/// randomized per process, so a restarted host would derive a different key for the same message and a
/// retry could publish or send it twice.
/// </summary>
public static class StableIdempotencyKey
{
    /// <summary>
    /// Returns the lower-case hexadecimal SHA-256 of the UTF-8 value; the same value gives the same digest in every process.
    /// </summary>
    public static string Digest(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
