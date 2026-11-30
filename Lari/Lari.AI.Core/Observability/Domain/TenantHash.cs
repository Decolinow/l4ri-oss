using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Core.Observability.Domain;

/// <summary>
/// A short, stable pseudonym of a tenant id for spans and log lines. Telemetry correlates "one tenant" without carrying the raw
/// id: the same tenant always gets the same 12-hex-character value, and an optional operator salt
/// (<c>Lari:Observability:TenantHashSalt</c>, installed once at startup with <see cref="UseSalt"/>) makes it impossible to confirm a
/// guessed tenant id from the hash alone. It is a pseudonym, not a secret: it must never be used for authorization or stored as
/// an identity.
/// </summary>
public static class TenantHash
{
    /// <summary>The value returned when there is no tenant: <c>none</c>.</summary>
    public const string Unknown = "none";

    private static volatile string? _defaultSalt;

    /// <summary>Sets the process-wide salt that spans and log lines share, so one tenant has one hash everywhere.</summary>
    public static void UseSalt(string? salt) => _defaultSalt = string.IsNullOrEmpty(salt) ? null : salt;

    /// <summary>The hash of <paramref name="tenantId"/>; <c>none</c> when there is no tenant.</summary>
    public static string Compute(string? tenantId, string? salt = null)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return Unknown;
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes((salt ?? _defaultSalt ?? string.Empty) + "\u001f" + tenantId.Trim()));
        return Convert.ToHexString(bytes, 0, 6).ToLowerInvariant();
    }
}
