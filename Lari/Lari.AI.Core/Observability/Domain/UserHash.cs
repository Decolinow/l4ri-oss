using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Core.Observability.Domain;

/// <summary>
/// A short, stable, keyed pseudonym of a user id for log lines: 16 lower-case hex characters, the first 8 bytes of
/// <c>HMAC-SHA256(key, tenantId + 0x1F + userId)</c>. The key (<c>Lari:Observability:UserHashKey</c>, at least 32 characters,
/// installed once at startup with <see cref="UseKey"/>) makes the value impossible to confirm for a guessed user id without the key;
/// the tenant is part of the message so the same user id in two tenants has two hashes. Without a key there is no hash
/// (<see cref="Compute"/> returns <c>null</c> and the log field is left out): never a plain hash of the id. The raw user id is never
/// logged by this feature. It is a pseudonym for correlation, never for authorization.
/// </summary>
public static class UserHash
{
    /// <summary>Shortest key, in characters, that <see cref="UseKey"/> accepts.</summary>
    public const int MinimumKeyLength = 32;

    private static volatile byte[]? _defaultKey;

    /// <summary>True when a key is installed.</summary>
    public static bool HasKey => _defaultKey is not null;

    /// <summary>
    /// Installs the process-wide key. A blank value removes it. A shorter key than <see cref="MinimumKeyLength"/> characters is
    /// refused (the message names the setting and never prints the value).
    /// </summary>
    public static void UseKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            _defaultKey = null;
            return;
        }

        if (key.Length < MinimumKeyLength)
        {
            throw new InvalidOperationException($"Lari:Observability:UserHashKey must be at least {MinimumKeyLength} characters.");
        }

        _defaultKey = Encoding.UTF8.GetBytes(key);
    }

    /// <summary>The hash of the user, or <c>null</c> when there is no user id or no key.</summary>
    public static string? Compute(string? tenantId, string? userId, string? key = null)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        var keyBytes = string.IsNullOrWhiteSpace(key) ? _defaultKey : Encoding.UTF8.GetBytes(key);
        if (keyBytes is null)
        {
            return null;
        }

        var message = Encoding.UTF8.GetBytes((tenantId?.Trim() ?? string.Empty) + "\u001f" + userId.Trim());
        var mac = HMACSHA256.HashData(keyBytes, message);
        return Convert.ToHexString(mac, 0, 8).ToLowerInvariant();
    }
}
