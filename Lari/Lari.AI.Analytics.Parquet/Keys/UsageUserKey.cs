using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Analytics.Parquet.Keys;

/// <summary>
/// The pseudonym a user id has in the exported files: <c>lower-hex(HMAC-SHA256(secret, tenantId + 0x1F + userId))</c>, 64 characters.
/// The key is stable inside a tenant (an analysis can group by user) and differs across tenants for the same user id. The raw id is
/// never written. Rotating or destroying the operator's secret unlinks every id exported with it; a key exported with another
/// secret is a different key.
/// </summary>
internal sealed class UsageUserKey
{
    private const byte Separator = 0x1F;

    private readonly byte[] _secret;

    public UsageUserKey(string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        _secret = Encoding.UTF8.GetBytes(secret);
    }

    /// <summary>The key of the user, or <see langword="null"/> for a blank user id (a row with no user).</summary>
    public string? Compute(string tenantId, string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        var tenant = Encoding.UTF8.GetBytes(tenantId);
        var user = Encoding.UTF8.GetBytes(userId);
        var message = new byte[tenant.Length + 1 + user.Length];
        tenant.CopyTo(message, 0);
        message[tenant.Length] = Separator;
        user.CopyTo(message, tenant.Length + 1);
        return Convert.ToHexStringLower(HMACSHA256.HashData(_secret, message));
    }
}
