using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Storage.Domain;

/// <summary>
/// Computes the folder name a tenant gets inside a provider: the tenant id itself when it is a safe, short
/// literal, otherwise <c>~</c> followed by 32 lower-case hex characters of the SHA-256 of the id. The <c>~</c>
/// cannot appear in a literal segment, so a hashed segment never collides with a literal one.
/// </summary>
public static partial class StorageTenantSegment
{
    [GeneratedRegex("^[A-Za-z0-9_-][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex LiteralPattern();

    /// <summary>
    /// Returns the folder name of the tenant: the id itself when it is 1 to 64 letters, digits, <c>.</c>, <c>_</c> or <c>-</c> not starting with <c>.</c> and not ending with <c>.</c>, otherwise <c>~</c> and 32 hexadecimal characters of its SHA-256. Throws when the id is blank.
    /// </summary>
    public static string For(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        if (LiteralPattern().IsMatch(tenantId) && !tenantId.EndsWith('.'))
        {
            return tenantId;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(tenantId));
        return "~" + Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }
}
