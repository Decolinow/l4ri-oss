using System.Security.Cryptography;
using System.Text;
using Lari.AI.Core.Runs.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace Lari.AI.Extensions.Web.RunHistory;

/// <summary>
/// Turns a store's keyset position (<see cref="RunSearchCursor"/>) into the opaque, tamper-proof cursor a client sees, and back. The token binds
/// the tenant, so a cursor of one tenant never verifies for another, and the sort order, so a cursor cannot be moved to a different order. A
/// client cannot edit, forge or reuse it across tenants: such a cursor does not verify and the route answers 400 <c>invalid_cursor</c>.
/// </summary>
/// <remarks>
/// The key comes from the host's data protection key ring (<see cref="IDataProtectionProvider"/>, the same ring that every replica shares, see
/// <c>Lari:DataProtection:KeysPath</c>): the protector authenticates the payload (an HMAC-SHA256 over the ciphertext, validated before the
/// payload is read), so a cursor stays valid across replicas and restarts. A host without data protection falls back to an HMAC-SHA256 key
/// generated when the process starts: cursors then stop verifying after a restart (the client reloads the list), never become forgeable.
/// The token is <c>v1.</c> plus URL-safe base64 and never grows past 400 characters.
/// </remarks>
public sealed class RunCursorProtector
{
    private const string Version = "v1.";
    private const string Purpose = "Lari.RunHistory.Cursor.v1";
    private static readonly byte[] ProcessKey = RandomNumberGenerator.GetBytes(32);

    private readonly IDataProtector? _protector;

    /// <param name="dataProtection">The host's data protection provider, or null for the process key.</param>
    public RunCursorProtector(IDataProtectionProvider? dataProtection = null)
        => _protector = dataProtection?.CreateProtector(Purpose);

    /// <summary>The cursor token for the position after the last run of a page.</summary>
    public string Protect(string tenantId, RunSearchCursor position)
    {
        var payload = $"{tenantId.Length}|{tenantId}|{position.Serialize()}";
        if (_protector is not null) return Version + _protector.Protect(payload);

        var bytes = Encoding.UTF8.GetBytes(payload);
        var mac = HMACSHA256.HashData(ProcessKey, bytes);
        return Version + WebEncoders.Base64UrlEncode([.. mac, .. bytes]);
    }

    /// <summary>Reads a token made by <see cref="Protect"/> for <paramref name="tenantId"/>; false for anything else (forged, edited, another tenant's, expired key).</summary>
    public bool TryUnprotect(string tenantId, string? token, RunSearchSort expected, out RunSearchCursor position)
    {
        position = default!;
        if (string.IsNullOrEmpty(token) || token.Length > 400 || !token.StartsWith(Version, StringComparison.Ordinal)) return false;
        try
        {
            string payload;
            var body = token[Version.Length..];
            if (_protector is not null)
            {
                payload = _protector.Unprotect(body);
            }
            else
            {
                var raw = WebEncoders.Base64UrlDecode(body);
                if (raw.Length <= 32) return false;
                var bytes = raw[32..];
                if (!CryptographicOperations.FixedTimeEquals(raw.AsSpan(0, 32), HMACSHA256.HashData(ProcessKey, bytes))) return false;
                payload = Encoding.UTF8.GetString(bytes);
            }

            var firstBar = payload.IndexOf('|');
            if (firstBar <= 0 || !int.TryParse(payload.AsSpan(0, firstBar), out var tenantLength) || tenantLength != tenantId.Length) return false;
            var tenantEnd = firstBar + 1 + tenantLength;
            if (payload.Length <= tenantEnd + 1 || payload[tenantEnd] != '|') return false;
            if (!string.Equals(payload.Substring(firstBar + 1, tenantLength), tenantId, StringComparison.Ordinal)) return false;
            return RunSearchCursor.TryParse(payload[(tenantEnd + 1)..], out position) && position.Sort == expected;
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException)
        {
            return false;
        }
    }
}
